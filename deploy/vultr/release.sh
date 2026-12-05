#!/usr/bin/env bash
# Runs on the server; publish.ps1 calls it. Swaps in a new build and keeps the previous one.
set -euo pipefail
BUNDLE="${1:?Usage: release.sh bundle.tar.gz}"
NEW="$(mktemp -d /opt/frontly/new.XXXXXX)"
trap 'rm -rf "$NEW"' EXIT
tar -xzf "$BUNDLE" -C "$NEW"

[ -f "$NEW/api/AiReceptionist.Api" ] || { echo "Bundle is incomplete."; exit 1; }
APPS=api
[ -f "$NEW/admin/AiReceptionist.SuperAdmin" ] && APPS="api admin"
chown -R root:root "$NEW"
chmod -R u=rwX,go=rX "$NEW"
chmod 755 "$NEW/api/AiReceptionist.Api"
[ -d "$NEW/admin" ] && chmod 755 "$NEW/admin/AiReceptionist.SuperAdmin"

for app in $APPS; do
  systemctl stop "frontly-$app"
  rm -rf "/opt/frontly/$app.previous"
  [ -d "/opt/frontly/$app" ] && mv "/opt/frontly/$app" "/opt/frontly/$app.previous"
  mv "$NEW/$app" "/opt/frontly/$app"
done
if [ -d "$NEW/landing" ]; then
  rm -rf /var/www/frontly-landing
  mv "$NEW/landing" /var/www/frontly-landing
fi

# The API first: its health check decides whether the release went through. Both apps bring the
# schema up to date at start-up (one at a time, under a database lock), so the order is not a
# correctness concern.
systemctl start frontly-api
for _ in $(seq 1 45); do
  curl -fs http://127.0.0.1:5200/health >/dev/null && break
  sleep 2
done
curl -fs http://127.0.0.1:5200/health >/dev/null || { journalctl -u frontly-api -n 40 --no-pager; echo "API did not start."; exit 1; }
if [ -d /opt/frontly/admin ]; then
  # Enabled here rather than at setup, so a server without the console does not try to start it,
  # and one with it brings it back after a reboot.
  systemctl enable --quiet frontly-admin
  systemctl restart frontly-admin
  sleep 5
  systemctl is-active --quiet frontly-admin || { journalctl -u frontly-admin -n 40 --no-pager; echo "Console did not start."; exit 1; }
fi
rm -f "$BUNDLE"
echo "Released. The health check passed; check the log for database errors: journalctl -u frontly-api -n 50"
