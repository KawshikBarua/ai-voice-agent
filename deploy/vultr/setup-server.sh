#!/usr/bin/env bash
# One-time setup of a fresh Ubuntu 24.04 server for Frontly. setup.ps1 uploads this folder and
# runs it; by hand, as root from this folder:
#   bash setup-server.sh yourdomain.com [--lock-passwords]
# --lock-passwords turns off SSH password sign-in. Pass it only once your key is known to work.
# Safe to run again: existing settings files in /etc/frontly are kept.
set -euo pipefail

DOMAIN="${1:?Usage: bash setup-server.sh yourdomain.com [--lock-passwords]}"
LOCK_PASSWORDS="${2:-}"
HERE="$(cd "$(dirname "$0")" && pwd)"
# sudo -u postgres cannot enter root's folders, and says so from any of them.
cd /
[ "$(id -u)" -eq 0 ] || { echo "Run as root."; exit 1; }
. /etc/os-release
[ "$VERSION_ID" = "24.04" ] || { echo "This script expects Ubuntu 24.04, found $VERSION_ID."; exit 1; }
# No dialogs: needrestart would otherwise stop apt and ask which services to restart.
export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=a

echo "==> Packages"
apt-get update
# A fresh image is weeks behind on security fixes.
apt-get -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold upgrade
apt-get install -y curl gpg openssl nginx certbot python3-certbot-nginx ufw libicu74 cron unattended-upgrades
# Security updates install themselves every day.
printf 'APT::Periodic::Update-Package-Lists "1";\nAPT::Periodic::Unattended-Upgrade "1";\n' \
  > /etc/apt/apt.conf.d/20auto-upgrades

echo "==> Firewall (SSH, HTTP, HTTPS only)"
ufw allow OpenSSH
ufw allow 'Nginx Full'
ufw --force enable

if [ "$LOCK_PASSWORDS" = "--lock-passwords" ]; then
  echo "==> SSH: keys only"
  # Read before cloud-init's 50-cloud-init.conf, and the first value read wins.
  printf 'PasswordAuthentication no\nKbdInteractiveAuthentication no\nPermitRootLogin prohibit-password\n' \
    > /etc/ssh/sshd_config.d/10-frontly.conf
  mkdir -p /run/sshd && sshd -t
  systemctl reload ssh || systemctl restart ssh
fi

if ! swapon --show | grep -q .; then
  echo "==> 2 GB swap file"
  fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
  echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi

echo "==> PostgreSQL 18"
# From the PostgreSQL project's own repository: the same major version as development, so a dump
# of the local database restores here (copy-database.ps1). It listens on localhost only.
apt-get install -y postgresql-common
/usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y
apt-get install -y postgresql-18
systemctl enable --now postgresql
# Everything below assumes the default port; a cluster left from another version would hold it.
pg_lsclusters -h | awk '$1 == "18" && $2 == "main" && $3 == "5432" { found = 1 } END { exit !found }' \
  || { pg_lsclusters; echo "PostgreSQL 18 is not on port 5432 (another version holds it?)."; exit 1; }
# Sized for a 4 GB server shared with the two apps; the rest of the defaults are fine at this size.
sudo -u postgres psql -q -v ON_ERROR_STOP=1 <<'SQL'
ALTER SYSTEM SET shared_buffers = '512MB';
ALTER SYSTEM SET effective_cache_size = '2GB';
ALTER SYSTEM SET maintenance_work_mem = '128MB';
ALTER SYSTEM SET listen_addresses = 'localhost';
SQL
systemctl restart postgresql

echo "==> App user and folders"
id frontly >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin frontly
mkdir -p /opt/frontly /var/www/frontly-landing /etc/frontly
chmod 700 /etc/frontly

if [ ! -f /etc/frontly/api.env ]; then
  echo "==> Database and settings"
  DB_PASSWORD="$(openssl rand -hex 24)"

  # The apps sign in as 'frontly', which owns its database and nothing else (not a superuser).
  # The password goes in on stdin rather than the command line, so it is not in the process list.
  sudo -u postgres psql -q -v ON_ERROR_STOP=1 <<SQL
\set pw '$DB_PASSWORD'
SELECT format('CREATE ROLE frontly LOGIN PASSWORD %L', :'pw')
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'frontly') \gexec
SELECT format('ALTER ROLE frontly LOGIN PASSWORD %L', :'pw') \gexec
SELECT 'CREATE DATABASE frontly OWNER frontly ENCODING ''UTF8'' TEMPLATE template0'
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'frontly') \gexec
REVOKE ALL ON DATABASE frontly FROM PUBLIC;
SQL

  # Pool sizes keep both apps together well under PostgreSQL's 100 connections.
  CONNECTION="Host=127.0.0.1;Port=5432;Database=frontly;Username=frontly;Password=$DB_PASSWORD"
  PLATFORM_KEY="$(openssl rand -hex 32)"
  umask 077

  cat > /etc/frontly/api.env <<ENV
ConnectionStrings__AiDB=$CONNECTION;Maximum Pool Size=40
# The database already exists, so the API only checks for it here rather than creating it.
ConnectionStrings__Master=$CONNECTION;Maximum Pool Size=2
Jwt__Secret=$(openssl rand -hex 48)
Platform__AdminKey=$PLATFORM_KEY
# Same value goes to the voice agent on LiveKit Cloud as FRONTLY_AGENT_KEY.
VoiceAgent__Secret=$(openssl rand -hex 32)
# Encrypts the LiveKit secret in the database. Keep a copy off this server.
Secrets__EncryptionKey=$(openssl rand -base64 32)
# Used only when the empty database is first seeded.
Seed__AdminPassword=$(openssl rand -hex 12)
Seed__SuperAdminPassword=$(openssl rand -hex 12)
Cors__AllowedOrigins__0=https://app.$DOMAIN
App__BaseUrl=https://app.$DOMAIN
Stripe__AppBaseUrl=https://app.$DOMAIN
ForwardedHeaders__KnownProxies__0=127.0.0.1
Osm__Contact=mailto:admin@$DOMAIN

# Fill in what you use, then: systemctl restart frontly-api
# LiveKit values are read only when the empty database is first created. Without the
# console, fill them in BEFORE the first publish.
LiveKit__Url=
LiveKit__ApiKey=
LiveKit__ApiSecret=
Smtp__Host=
Smtp__User=
Smtp__Password=
Smtp__FromAddress=no-reply@$DOMAIN
Stripe__SecretKey=
Stripe__WebhookSecret=
Anthropic__ApiKey=
Push__PublicKey=
Push__PrivateKey=
Push__Subject=mailto:admin@$DOMAIN
ENV

  cat > /etc/frontly/admin.env <<ENV
ConnectionStrings__AiDB=$CONNECTION;Maximum Pool Size=10
Platform__AdminKey=$PLATFORM_KEY
Platform__ApiBaseUrl=http://127.0.0.1:5200
Landing__AllowedOrigins__0=https://$DOMAIN
Landing__AllowedOrigins__1=https://www.$DOMAIN
ForwardedHeaders__KnownProxies__0=127.0.0.1
# Two-step sign-in (see README):
ConsoleMfa__TotpSecret=
ENV

  printf 'PGPASSWORD=%s\n# Optional off-server copy, e.g. r2:frontly-backups (set up with: rclone config)\nRCLONE_REMOTE=\n' "$DB_PASSWORD" > /etc/frontly/backup.env
  umask 022
fi

echo "==> Services"
install -m 644 "$HERE/frontly-api.service" "$HERE/frontly-admin.service" /etc/systemd/system/
systemctl daemon-reload
systemctl enable frontly-api   # release.sh starts the console only if you publish it

echo "==> Nginx"
sed "s/__DOMAIN__/$DOMAIN/g" "$HERE/nginx.conf" > /etc/nginx/sites-available/frontly
ln -sf /etc/nginx/sites-available/frontly /etc/nginx/sites-enabled/frontly
rm -f /etc/nginx/sites-enabled/default
# Certbot rewrites this file, so re-run certbot if this script is run again.
nginx -t
systemctl reload nginx

echo "==> Nightly database backup"
install -d -o root -g root -m 700 /var/backups/frontly
install -m 700 "$HERE/backup.sh" /usr/local/sbin/frontly-backup
echo '17 8 * * * root /usr/local/sbin/frontly-backup >> /var/log/frontly-backup.log 2>&1' > /etc/cron.d/frontly-backup

install -m 700 "$HERE/restore-database.sh" /usr/local/sbin/frontly-restore-database

echo
echo "Server ready. Next: publish from your PC (publish.ps1), then run certbot. See README.md."
[ -f /var/run/reboot-required ] && echo "The updates need a restart: run 'reboot' now, then carry on." || true
