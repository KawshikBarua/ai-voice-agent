#!/usr/bin/env bash
# Read-only security report for the Frontly server: changes nothing. security-check.ps1 sends it:
#   bash -s -- DAYS [FINGERPRINT,...] < security-check.sh
# FINGERPRINT,... are the SSH keys of the PC asking, so the report can tell them apart.
# Output: "## " starts a section, "OK " is as it should be, "!! " is worth a look.
set -uo pipefail
export LC_ALL=C
cd /
DAYS=${1:-7}
[[ $DAYS =~ ^[0-9]+$ ]] || DAYS=7
PC_KEYS=",${2:-},"
SINCE="$DAYS days ago"
ME=${SSH_CLIENT%% *}

say()     { printf '%s\n' "$*"; }
ok()      { printf 'OK %s\n' "$*"; }
warn()    { printf '!! %s\n' "$*"; }
section() { printf '\n## %s\n' "$*"; }
sql()     { sudo -u postgres psql -X -tA -d frontly -c "$1" 2>/dev/null; }

# ---------------------------------------------------------------------------------------------
section "Who logged in to the server (last $DAYS days)"
journalctl -u ssh --since "$SINCE" -o short-iso --no-pager -q |
  sed -nE 's/^([0-9-]+T[0-9:]{5}).* Accepted ([a-z-]+) for ([^ ]+) from ([^ ]+) port .*/\1 \2 \3 \4/p' |
  awk '{ ip = $4; n[ip]++; if (!(ip in first)) first[ip] = $1; last[ip] = $1
         if ($2 != "publickey") { pw[ip]++; lastpw[ip] = $1 }
         users[ip] = users[ip] (index(users[ip], $3) ? "" : " " $3) }
       END { for (ip in n) printf "%s|%d|%s|%s|%d|%s|%s\n", ip, n[ip], first[ip], last[ip], pw[ip] + 0, lastpw[ip] "-", users[ip] }' |
  sort -t'|' -k4 > /tmp/frontly-logins.$$
if [ ! -s /tmp/frontly-logins.$$ ]; then
  say "Nobody."
else
  while IFS='|' read -r ip count first last pw lastpw users; do
    line="$ip, as$users: $count time(s), ${first/T/ } to ${last/T/ } UTC"
    lastpw=${lastpw%-}
    if [ "$ip" = "$ME" ]; then
      ok "$line (this PC)"
      # Setting the server up signs in with the root password once, before it turns that off.
      [ "$pw" -gt 0 ] && say "Of these, $pw with the root password (last ${lastpw/T/ } UTC): the server setup does that once, before password login is turned off."
    elif [ "$pw" -gt 0 ]; then
      warn "$line, $pw of them WITH THE ROOT PASSWORD (last ${lastpw/T/ } UTC), from an address that is not this PC's right now. If that was not you, get help now."
    else
      warn "$line. Not this PC's address right now: you from another network (phone, office)? If not, get help."
    fi
  done < /tmp/frontly-logins.$$
fi
rm -f /tmp/frontly-logins.$$

section "Logged in right now"
now=$(who)
if [ -z "$now" ]; then
  say "Nobody has a terminal open on the server (this check itself does not count)."
else
  while read -r line; do
    case "$line" in *"($ME)"*) ok "$line (this PC)" ;; *) warn "$line" ;; esac
  done <<< "$now"
fi

# ---------------------------------------------------------------------------------------------
section "Who can log in"
# No grep -q in these pipes: it stops reading early, and with pipefail the writer's broken pipe
# would read as "not found".
if sshd -T 2>/dev/null | grep -x 'passwordauthentication no' >/dev/null; then
  ok "Password login is off: only a holder of an SSH key below can get in."
else
  warn "Password login is ON: anyone who guesses the root password can get in."
fi
for keys in /root/.ssh/authorized_keys /home/*/.ssh/authorized_keys; do
  [ -s "$keys" ] || continue
  owner=$(stat -c %U "$keys")
  ssh-keygen -lf "$keys" 2>/dev/null | while read -r bits fp rest; do
    case "$PC_KEYS" in
      *",$fp,"*) ok "$owner: key $rest (this PC's key)" ;;
      *) warn "$owner: key $rest ($fp) is not this PC's. If you did not add it, someone else can log in." ;;
    esac
  done
done
for home in /home/*; do
  [ -d "$home" ] && [ ! -s "$home/.ssh/authorized_keys" ] && say "$(basename "$home"): has no key, so cannot log in."
done

# ---------------------------------------------------------------------------------------------
section "Failed attempts to log in to the server (last $DAYS days)"
journalctl -u ssh --since "$SINCE" --no-pager -q |
  grep -E '(Connection closed by|Disconnected from) (authenticating|invalid) user' > /tmp/frontly-fails.$$
attempts=$(wc -l < /tmp/frontly-fails.$$)
if [ "$attempts" -eq 0 ]; then
  ok "None."
else
  sources=$(awk '{ for (i = 1; i <= NF; i++) if ($i == "port") { print $(i-1); break } }' /tmp/frontly-fails.$$ | sort -u | wc -l)
  ok "$attempts attempts from $sources addresses, all refused (password login is off). Automated bots: normal for any server."
  say "Most active:"
  awk '{ for (i = 1; i <= NF; i++) if ($i == "port") { print $(i-1); break } }' /tmp/frontly-fails.$$ |
    sort | uniq -c | sort -rn | head -5 | awk '{ printf "   %5d  %s\n", $1, $2 }'
  say "Usernames tried: $(awk '{ for (i = 1; i <= NF; i++) if ($i == "user") { u = $(i+1); if (u ~ /^[0-9a-f.:]+$/) u = "(none)"; print u; break } }' /tmp/frontly-fails.$$ |
    sort | uniq -c | sort -rn | head -8 | awk '{ printf "%s%s", sep, $2; sep = ", " }')"
fi
rm -f /tmp/frontly-fails.$$

section "Firewall"
if ufw status 2>/dev/null | grep '^Status: active' >/dev/null; then
  open=$(ufw status | sed -nE '/\(v6\)/d; s/^(.*[^ ]) +ALLOW.*/\1/p' |
    sed -E 's#^(22/tcp|OpenSSH)$#SSH (port 22)#; s#^Nginx Full$#web (ports 80 and 443)#' | sort -u | paste -sd, | sed 's/,/, /g')
  ok "On. Open to the internet: only $open."
else
  warn "The firewall is OFF."
fi
blocked=$(journalctl -k --since "$SINCE" --no-pager -q | grep -c 'UFW BLOCK')
say "$blocked connections to closed ports were blocked."

# ---------------------------------------------------------------------------------------------
section "Website (last $DAYS days)"
days_pattern=$(for i in $(seq 0 $((DAYS - 1))); do date -d "-$i day" '+[%d/%b/%Y:'; done)
zcat -f /var/log/nginx/access.log* 2>/dev/null | grep -F "$days_pattern" > /tmp/frontly-web.$$
say "$(wc -l < /tmp/frontly-web.$$) requests in all."

# Scanners ask every server for files that leak secrets (.env, .git) or for software it may run
# (WordPress, PHP). The web app answers any address it does not know with its own start page, so
# a 200 is harmless unless a real file of that name exists on the server.
probes=$(awk '{ print $7, $9 }' /tmp/frontly-web.$$ |
  grep -iE '^[^ ]*(\.env|\.git|wp-|wordpress|xmlrpc|\.php|phpmyadmin|actuator|cgi-bin|\.aws|\.ssh|\.sql|\.bak|server-status|\.ds_store)')
if [ -z "$probes" ]; then
  ok "No scanning for leaked files or common software."
else
  real=""
  while read -r path status; do
    file="/opt/frontly/api/wwwroot${path%%\?*}"
    [ "$status" = 200 ] && [ -f "$file" ] && real="$real $path"
  done <<< "$probes"
  total=$(printf '%s\n' "$probes" | wc -l)
  if [ -n "$real" ]; then
    warn "Scanners got real files:$real. Tell someone."
  else
    ok "$total scanner requests (for .env, .git, WordPress and the like) found nothing: there is nothing of that kind here."
  fi
  say "Most asked for: $(printf '%s\n' "$probes" | awk '{ print $1 }' | sort | uniq -c | sort -rn | head -5 | awk '{ printf "%s%s", sep, $2; sep = ", " }')"
fi

logins=$(grep -F '"POST /api/v1/auth/login ' /tmp/frontly-web.$$)
if [ -z "$logins" ]; then
  say "Web app sign-ins: none."
else
  good=$(printf '%s\n' "$logins" | awk '$9 == 200' | wc -l)
  bad=$(printf '%s\n' "$logins" | awk '$9 == 401' | wc -l)
  slowed=$(printf '%s\n' "$logins" | awk '$9 == 429' | wc -l)
  say "Web app sign-ins: $good succeeded, $bad wrong password, $slowed turned away for trying too often."
  printf '%s\n' "$logins" | awk '$9 == 401 || $9 == 429 { print $1 }' | sort | uniq -c | sort -rn |
    awk '$1 >= 20 { printf "!! %s failed sign-ins from %s: someone may be guessing passwords. The app slows them down and locks the email for a while.\n", $1, $2 }'
fi
rm -f /tmp/frontly-web.$$

# ---------------------------------------------------------------------------------------------
section "Accounts (last $DAYS days)"
supers=$(sql "SELECT count(*) FROM users WHERE role = 'SuperAdmin' AND NOT isdeleted")
if [ "$supers" = 1 ]; then
  ok "One console account: $(sql "SELECT email FROM users WHERE role = 'SuperAdmin' AND NOT isdeleted")."
else
  warn "$supers console (super admin) accounts. There should be exactly one."
fi
new_users=$(sql "SELECT '   ' || u.email || ' (' || u.role || ', ' || o.name || ', ' || to_char(u.createdat, 'YYYY-MM-DD HH24:MI') || ' UTC)'
                 FROM users u JOIN organizations o ON o.id = u.organizationid
                 WHERE u.createdat > (now() AT TIME ZONE 'utc') - interval '$DAYS days' ORDER BY u.createdat")
new_orgs=$(sql "SELECT '   ' || name || ' (' || to_char(createdat, 'YYYY-MM-DD HH24:MI') || ' UTC)'
                FROM organizations WHERE createdat > (now() AT TIME ZONE 'utc') - interval '$DAYS days' ORDER BY createdat")
if [ -z "$new_users$new_orgs" ]; then
  say "No new accounts or businesses."
else
  say "New businesses and logins. Check you know them:"
  [ -n "$new_orgs" ] && say "  Businesses:" && say "$new_orgs"
  [ -n "$new_users" ] && say "  Logins:" && say "$new_users"
fi

# ---------------------------------------------------------------------------------------------
section "Server health"
for unit in frontly-api frontly-admin nginx postgresql@18-main; do
  if systemctl is-active --quiet "$unit"; then ok "$unit is running."; else warn "$unit is NOT running."; fi
done
for cert in /etc/letsencrypt/live/*/cert.pem; do
  [ -f "$cert" ] || continue
  name=$(basename "$(dirname "$cert")")
  left=$(( ($(date -d "$(openssl x509 -enddate -noout -in "$cert" | cut -d= -f2)" +%s) - $(date +%s)) / 86400 ))
  if [ "$left" -ge 14 ]; then ok "HTTPS certificate for $name: $left days left (it renews by itself)."
  else warn "HTTPS certificate for $name runs out in $left days and has not renewed."; fi
done
used=$(df --output=pcent / | tail -1 | tr -dc 0-9)
if [ "$used" -lt 85 ]; then ok "Disk $used% full."; else warn "Disk $used% full."; fi
say "Memory free: $(free -m | awk '/^Mem:/ { print $7 }') MB of $(free -m | awk '/^Mem:/ { print $2 }') MB."
newest=$(ls -t /var/backups/frontly/frontly_*.dump 2>/dev/null | head -1)
if [ -z "$newest" ]; then
  # The folder is made at setup; on a server set up within the last day and a half the first
  # nightly backup (08:17 UTC) may simply not have come round yet.
  setup_age=$(( ($(date +%s) - $(stat -c %Y /var/backups/frontly 2>/dev/null || echo 0)) / 3600 ))
  if [ "$setup_age" -le 36 ]; then say "No database backup yet: the first nightly one runs at 08:17 UTC."
  else warn "No database backup at all: the nightly backup is not running."; fi
else
  age=$(( ($(date +%s) - $(stat -c %Y "$newest")) / 3600 ))
  if [ "$age" -le 36 ]; then ok "Last database backup $age hours ago."; else warn "Last database backup $age hours ago: the nightly backup is not running."; fi
fi
if [ -f /var/run/reboot-required ]; then
  warn "Security updates are waiting for a restart of the server (Vultr page: Restart, or: ssh root@SERVER reboot)."
else
  ok "Security updates install by themselves; none is waiting for a restart."
fi
