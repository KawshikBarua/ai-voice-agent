# Deploying Frontly to Vultr (no Docker)

One Ubuntu server runs everything except the voice agent, which stays on LiveKit Cloud.

| Address | Serves |
| --- | --- |
| `app.yourdomain.com` | Web app and API |
| `yourdomain.com` | Landing page |
| *(no public address)* | Super admin console: only through an SSH tunnel from your PC (`admin.ps1`) |

Every command below runs in PowerShell **on your PC, from the project folder**
(`D:\Project\ai-voice-agent`) unless it says otherwise. Replace `SERVER_IP` and `yourdomain.com`.

| Script | What it does | When |
| --- | --- | --- |
| `setup.ps1` | Installs and configures the server | Once |
| `copy-database.ps1` | Copies your PC's database to the server | Once, optional |
| `publish.ps1` | Builds everything and releases it | Every release |
| `point-agent.ps1` | Points the LiveKit Cloud voice agent at the server | Once, after HTTPS |
| `admin.ps1` | Opens the super admin console in your browser, privately | Whenever you need it |
| `set-console-login.ps1` | Changes the console's sign-in email and password (it asks for the password) | When you want your own sign-in |
| `security-check.ps1` | Shows who logged in to the server, who tried to, and the server's health. Changes nothing | Whenever you like, weekly is good |

## 0. On your PC, before you start

1. **Update the .NET SDK.** The server gets .NET security fixes only through what your PC bundles,
   and `publish.ps1` refuses to release a runtime that misses one:

       winget install Microsoft.DotNet.SDK.10

   Open a new PowerShell window afterwards.
2. **Make an SSH key**, if you have none (`~\.ssh\id_ed25519.pub` missing). A passphrase is optional:

       ssh-keygen -t ed25519

3. **Have a domain** and access to its DNS settings.
4. **Make a new LiveKit API key.** The current secret was exposed once, so it is replaced as part of
   the move: LiveKit Cloud → Settings → API Keys → Create key. Keep the window open; the secret is
   shown only once. Put the new key and secret in `agent\.env.local` (`LIVEKIT_API_KEY`,
   `LIVEKIT_API_SECRET`). The old key is deleted in step 8.

## 1. Create the server (Vultr website)

1. Vultr → **Deploy** → **Cloud Compute – Shared CPU**.
2. Location: a US region close to your customers (for example New Jersey or Chicago).
3. Image: **Ubuntu 24.04 LTS x64**.
4. Plan: **2 vCPU, 4 GB memory** or more.
5. **SSH Keys → Add**: paste the output of `Get-Content $env:USERPROFILE\.ssh\id_ed25519.pub`.
6. Turn on **Automatic Backups** (a whole-server copy, separate from the nightly database backup).
7. Deploy, wait until it says *Running*, and copy its **IP address**.

There is no need for a Vultr firewall group: the server's own firewall allows only SSH, HTTP and
HTTPS. If you add one anyway, allow ports 22, 80 and 443.

## 2. Point DNS at the server

At your domain's DNS provider add **A records** for `app`, `@` and `www`, each with the server's
IP. If the landing page is hosted elsewhere, add only `app`, and add `-SkipLanding` to every
`publish.ps1` command. On Cloudflare, set each record to **DNS only** (grey cloud). The console
needs no record: it has no public address. Check (it can take a few minutes):

    Resolve-DnsName app.yourdomain.com

## 3. Set up the server

    .\deploy\vultr\setup.ps1 -Server root@SERVER_IP -Domain yourdomain.com

It takes a few minutes. It installs security updates, the firewall, nginx and PostgreSQL 18,
creates the `frontly` database and login with a random password, writes every setting to
`/etc/frontly`, and schedules a nightly database backup. If the server was created without your
key, it asks for the root password from the Vultr page once and copies the key over. Then it turns
off password sign-in to the server, so only your key gets in (`-KeepPasswordLogin` leaves it on).
If you lose the key, use **View Console** on the Vultr page.

If it ends with *"The updates need a restart"*: `ssh root@SERVER_IP reboot`, and wait a minute.

## 4. Fill in the service keys

    ssh root@SERVER_IP
    nano /etc/frontly/api.env

Save with Ctrl+O, Enter, Ctrl+X. Fill in what you use; anything left empty is simply switched off:

| Setting | Needed for |
| --- | --- |
| `Smtp__Host`, `Smtp__User`, `Smtp__Password` (port 587) | Forgotten-password emails. Without them nobody can reset a password. |
| `Stripe__SecretKey`, `Stripe__WebhookSecret` | Card payments (step 9) |
| `Push__PublicKey`, `Push__PrivateKey` | Browser notifications. Make a pair on your PC: `dotnet run --project backend/AiReceptionist.Api -- vapid` |
| `Anthropic__ApiKey` | Suggested bookings from transferred calls |
| `Osm__Contact` | Already `mailto:admin@yourdomain.com`; change it if that mailbox does not exist |

Leave `LiveKit__*` empty: you enter LiveKit in the console in step 8. Every other line was generated
for this server; do not change them. **Keep a copy of this file somewhere safe** (a password
manager): without `Secrets__EncryptionKey` a database backup cannot be fully used.

After changing it later: `systemctl restart frontly-api`.

## 5. Your data (choose one)

**A. Start fresh.** Do nothing. The first publish creates a demo business and the console account.

**B. Bring the database on this PC.** Before the first publish:

    .\deploy\vultr\copy-database.ps1 -Server root@SERVER_IP

It copies the database named in `backend\AiReceptionist.Api\appsettings.Local.json` (all
organizations, accounts, calls and appointments; not the request log). On the server it is
restored beside the existing database and swapped in only when complete; the old one is saved in
`/var/backups/frontly`. Because the demo accounts' passwords are printed in the main README,
`superadmin@demo.com` and `admin@demo.com` get the server's own passwords (step 7); other accounts
keep theirs. Everyone signs in again, and the LiveKit secret is cleared (you enter the new one in
step 8). It refuses to replace a database that already holds real data unless you add `-Overwrite`.

**C. Bring data from the old SQL Server database.** Before the first publish:

1. Stop everything that writes to SQL Server (the API, the console and the voice agent).
2. Find the database password: `ssh root@SERVER_IP "grep ConnectionStrings__AiDB /etc/frontly/api.env"`
3. In a second PowerShell window, open a tunnel and leave it open: `ssh -N -L 5433:127.0.0.1:5432 root@SERVER_IP`
4. Try it, then run it again without `--dry-run`:

       dotnet run --project backend/AiReceptionist.DataTransfer -- `
         --from "Server=localhost\SQLEXPRESS;Database=AiDB;Trusted_Connection=True;TrustServerCertificate=True;" `
         --to "Host=127.0.0.1;Port=5433;Database=frontly;Username=frontly;Password=PASSWORD_FROM_STEP_2" `
         --dry-run

## 6. Publish

    .\deploy\vultr\publish.ps1 -Server root@SERVER_IP -Domain yourdomain.com

It builds your working folder as it is now (uncommitted changes included): the web app, the API,
the console and the landing page, with their own .NET runtime, so the server needs no .NET. On the
server it keeps the previous release, starts the new one and checks its health. Run the same command
for every later release.

`-SkipAdmin -SkipLanding` publishes only the web app and API.

## 7. Turn on HTTPS and sign in

On the server (it asks for an email for expiry notices, and for you to accept Let's Encrypt's terms):

    ssh -t root@SERVER_IP "certbot --nginx --redirect -d app.yourdomain.com -d yourdomain.com -d www.yourdomain.com"

Leave out the last two if the landing page is hosted elsewhere. Certificates renew by themselves. Sign-in does not work
until HTTPS is on.

The passwords for the two built-in accounts:

    ssh root@SERVER_IP "grep Seed__ /etc/frontly/api.env"

- **Console** — `superadmin@demo.com` with `Seed__SuperAdminPassword`. It has no public address;
  open it from your PC with the command below. It opens http://localhost:5301 in your browser
  (Chrome, Edge or Firefox) through an encrypted SSH tunnel, so only a PC with your SSH key can
  reach it. Keep that PowerShell window open while you use the console.

      .\deploy\vultr\admin.ps1 -Server root@SERVER_IP

- **Web app** — https://app.yourdomain.com — `admin@demo.com` with `Seed__AdminPassword` (the demo
  business), or your own accounts if you copied your data.

**Turn on two-step sign-in for the console** (it controls every customer's account):

    ssh root@SERVER_IP /opt/frontly/admin/AiReceptionist.SuperAdmin totp

Add the key it prints to your authenticator app, put it after `ConsoleMfa__TotpSecret=` in
`/etc/frontly/admin.env` on the server (`nano`, as in step 4), then
`ssh root@SERVER_IP systemctl restart frontly-admin`, and sign in again to check it asks for a code.

## 8. Connect the voice agent

1. Console (`admin.ps1`) → **LiveKit**: enter the project URL and the **new** API key and secret from step 0.
2. Point the agent on LiveKit Cloud at the server (it reads the agent key from the server, restarts
   the agent, and removes the ngrok tunnel task that exposed the API on your PC):

       .\deploy\vultr\point-agent.ps1 -Server root@SERVER_IP -Domain yourdomain.com

3. LiveKit Cloud → Settings → **Webhooks**: change the URL to
   `https://app.yourdomain.com/api/v1/webhooks/livekit` and choose the **new** key as signing key.
4. Console → each organization → **Re-sync**, then **Test call**.
5. LiveKit Cloud → Settings → API Keys: **delete the old key**.

From now on the cloud agent answers calls for the server. Do not run the agent on your PC
(`npm run dev`) against the same LiveKit project: LiveKit would hand it live calls too. Use a
second LiveKit project for development.

## 9. Stripe (only if you take card payments)

Stripe dashboard → Developers → Webhooks → add an endpoint at
`https://app.yourdomain.com/api/v1/webhooks/stripe` with the events `invoice.created`,
`invoice.finalized`, `invoice.paid`, `invoice.payment_failed`, `checkout.session.completed` and
`customer.subscription.*`. Put its signing secret (`whsec_...`) and your secret key in
`/etc/frontly/api.env` (step 4), then `systemctl restart frontly-api`. Use live keys (`sk_live_`)
for real customers.

## 10. Backups off the server

A database backup runs every night into `/var/backups/frontly` (kept 7 days). To keep a copy
elsewhere too, on the server: `apt install rclone`, `rclone config` (for example Cloudflare R2),
then set `RCLONE_REMOTE` in `/etc/frontly/backup.env`. Test it with `/usr/local/sbin/frontly-backup`.

Practise a restore once:

    systemctl stop frontly-api frontly-admin
    set -a; . /etc/frontly/backup.env; set +a
    pg_restore --clean --if-exists -h 127.0.0.1 -U frontly -d frontly /var/backups/frontly/frontly_YYYYMMDD_HHMM.dump
    systemctl start frontly-api frontly-admin

## Final check

- https://app.yourdomain.com/health says `Healthy`, with the padlock (and on the landing page, if served here).
- Sign in to the web app and the console (with the two-step code).
- A test call from the console is answered, and appears under Calls.
- *Forgot password* on the web app sends an email.
- `ssh root@SERVER_IP /usr/local/sbin/frontly-backup` writes a backup.
- Then turn off the API on your PC: the cloud agent no longer uses it.

## Day to day (on the server)

    journalctl -u frontly-api -f          # live API log (frontly-admin for the console)
    systemctl restart frontly-api         # after editing api.env
    apt update && apt upgrade             # monthly; security updates also install themselves daily
    sudo -u postgres psql frontly         # SQL prompt on the live database

Roll back a bad release: stop the services, rename `/opt/frontly/api.previous` and
`admin.previous` back to `api` and `admin`, start them. Database changes are not rolled back.

Each month, after Microsoft's .NET update (second Tuesday), run `winget install
Microsoft.DotNet.SDK.10` on your PC and publish again: that is how the server gets .NET fixes.
