#!/usr/bin/env bash
# Replaces the server's frontly database with a dump of another one. copy-database.ps1 makes the
# dump from your PC's database and runs this; it is installed as /usr/local/sbin/frontly-restore-database.
#   frontly-restore-database /root/frontly/local.dump [--overwrite]
# The dump is restored into a new database, which takes the old one's place only once it is
# complete; the old one is saved to /var/backups/frontly first.
set -euo pipefail
DUMP="${1:?Usage: frontly-restore-database FILE.dump [--overwrite]}"
[ "$(id -u)" -eq 0 ] || { echo "Run as root."; exit 1; }
[ -f "$DUMP" ] || { echo "No such file: $DUMP"; exit 1; }
DUMP="$(realpath "$DUMP")"
# sudo -u postgres cannot enter root's folders, and says so from any of them.
cd /
# A dump that cannot be listed cannot be restored; check before anything is touched.
pg_restore --list "$DUMP" >/dev/null

# api.env is not sourced: its connection strings contain ';'.
setting() { sed -n "s/^$1=//p" /etc/frontly/api.env; }
ADMIN_PW="$(setting Seed__AdminPassword)"
SUPER_PW="$(setting Seed__SuperAdminPassword)"
[ -n "$ADMIN_PW" ] && [ -n "$SUPER_PW" ] || { echo "Seed passwords missing from /etc/frontly/api.env."; exit 1; }

# A new server holds nothing, or only the demo business the API seeds (one organization, two
# accounts). Anything more is somebody's data.
IN_USE="$(sudo -u postgres psql -d frontly -Atq -c \
  "SELECT (SELECT count(*) FROM organizations) > 1 OR (SELECT count(*) FROM users) > 2" 2>/dev/null || echo f)"
if [ "$IN_USE" = "t" ] && [ "${2:-}" != "--overwrite" ]; then
  echo "The server's database already holds more than the demo business. Nothing was changed."
  echo "To replace it anyway, run again with --overwrite (copy-database.ps1 -Overwrite)."
  exit 1
fi

# PostgreSQL runs as its own user, which cannot read root's folders: work in one it owns.
WORK="$(mktemp -d)"
chown postgres "$WORK"
install -o postgres -m 600 "$DUMP" "$WORK/restore.dump"
trap 'rm -rf "$WORK"' EXIT

echo "==> Restoring into a new database"
sudo -u postgres psql -q -v ON_ERROR_STOP=1 <<'SQL'
DROP DATABASE IF EXISTS frontly_incoming;
CREATE DATABASE frontly_incoming OWNER frontly ENCODING 'UTF8' TEMPLATE template0;
REVOKE ALL ON DATABASE frontly_incoming FROM PUBLIC;
SQL
# Every object is created as, and so owned by, the apps' own login.
sudo -u postgres pg_restore --no-owner --no-privileges --role=frontly --single-transaction \
  --exit-on-error -d frontly_incoming "$WORK/restore.dump"

# The demo accounts' development passwords are printed in the README, so they get this server's
# own random ones (the Seed__ values, as on a new installation). Sign-ins and browser
# notification sign-ups from the other machine are dropped, and the LiveKit secret, encrypted with
# the other machine's key, is cleared: enter it again in the console.
sudo -u postgres psql -q -d frontly_incoming -v ON_ERROR_STOP=1 \
  -v admin_pw="$ADMIN_PW" -v super_pw="$SUPER_PW" <<'SQL'
BEGIN;
CREATE SCHEMA restore_tmp;
CREATE EXTENSION pgcrypto SCHEMA restore_tmp;
UPDATE users SET passwordhash = restore_tmp.crypt(:'super_pw', restore_tmp.gen_salt('bf', 11))
 WHERE lower(email) = 'superadmin@demo.com';
UPDATE users SET passwordhash = restore_tmp.crypt(:'admin_pw', restore_tmp.gen_salt('bf', 11))
 WHERE lower(email) = 'admin@demo.com';
DROP EXTENSION pgcrypto;
DROP SCHEMA restore_tmp;
DELETE FROM refreshtokens;
DELETE FROM pushdevices;
UPDATE livekitconnection SET apisecret = NULL;
COMMIT;
SQL

echo "==> Saving the current database"
install -d -o root -g root -m 700 /var/backups/frontly
SAVED="/var/backups/frontly/before-restore_$(date -u +%Y%m%d_%H%M%S).dump"
sudo -u postgres pg_dump -d frontly --format=custom --file="$WORK/before.dump"
mv "$WORK/before.dump" "$SAVED"

echo "==> Switching over"
RUNNING=""
for app in api admin; do
  if systemctl is-active --quiet "frontly-$app"; then RUNNING="$RUNNING $app"; fi
  systemctl stop "frontly-$app" 2>/dev/null || true
done
trap 'rm -rf "$WORK"; for app in $RUNNING; do systemctl start "frontly-$app"; done' EXIT
# DROP DATABASE cannot run in a transaction, so this is two steps; between them neither app runs.
sudo -u postgres psql -q -v ON_ERROR_STOP=1 <<'SQL'
DROP DATABASE frontly WITH (FORCE);
ALTER DATABASE frontly_incoming RENAME TO frontly;
SQL

rm -f "$DUMP"
echo "Restored. The database as it was before is in $SAVED"
