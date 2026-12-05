#!/usr/bin/env bash
# Nightly full backup of the frontly database. Keeps 7 days on this server and copies off-server
# if configured. Restore with: pg_restore --clean --if-exists -h 127.0.0.1 -U frontly -d frontly FILE
set -euo pipefail
set -a; . /etc/frontly/backup.env; set +a
DIR=/var/backups/frontly
FILE="$DIR/frontly_$(date -u +%Y%m%d_%H%M).dump"

# Custom format: compressed, and restorable table by table.
pg_dump -h 127.0.0.1 -U frontly -d frontly --format=custom --compress=6 --file="$FILE.partial"
# A dump that cannot be listed cannot be restored; never keep one as if it were good.
pg_restore --list "$FILE.partial" >/dev/null
mv "$FILE.partial" "$FILE"
find "$DIR" -name 'frontly_*.dump' -mtime +7 -delete

if [ -n "${RCLONE_REMOTE:-}" ]; then
  rclone copy "$FILE" "$RCLONE_REMOTE"
else
  echo "WARNING: backup is only on this server. Set RCLONE_REMOTE in /etc/frontly/backup.env."
fi
echo "$(date -u -Is) backup written: $FILE"
