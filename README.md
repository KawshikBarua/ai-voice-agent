# Frontly SaaS Platform

Multi-tenant SaaS platform that automates inbound phone calls with AI voice agents (LiveKit) and
gives businesses a dashboard for appointments, customers, services, products, knowledge base and calls.
Industry-independent: clinics, plumbers, salons, law firms — any appointment-based business.

Built from the SRS in `Preview.md`; UI design follows the MediApp-style mockup
(soft-teal background, off-white shell, white rounded cards, black pill buttons, yellow promo accents).

## Structure

```
ai-voice-agent/
├─ backend/AiReceptionist.Api/         ASP.NET Core 10 Web API (Dapper + PostgreSQL + JWT) — the tenant API
├─ backend/AiReceptionist.SuperAdmin/  ASP.NET Core 10 MVC platform console (Razor + cookie auth)
├─ backend/Shared/                     Source files compiled into both server apps (database schema, entities, cycle maths)
├─ backend/AiReceptionist.DataTransfer/ One-off copy of an existing SQL Server database into PostgreSQL
├─ frontend/                           React + Vite (Router, Zustand, React Query, Tailwind v4, Framer Motion)
└─ database/postgresql/                The schema, ER diagram and design notes (the apps apply the schema at startup)
```

Both server applications share one database and one schema definition,
[`backend/Shared/DatabaseSchema.cs`](backend/Shared/DatabaseSchema.cs), generated from
`database/postgresql/01_schema.sql`. Each app applies it at startup — idempotently, and one at a time
under a database lock — so the two can start in any order and never disagree about a table.

## Database — PostgreSQL

The platform uses PostgreSQL 16 or later. The design (32 tables, ER diagram, decisions) is in
[`database/postgresql/`](database/postgresql/).

- On startup the API **creates the database** (when the `Master` connection string is set), applies the
  schema and seeds a demo business if it is empty.
- Every tenant table carries `OrganizationId` (strict tenant isolation) and uses soft delete.
- Passwords are stored only as BCrypt hashes; a check constraint rejects anything else.
- Refresh tokens are kept 30 days past their expiry, then deleted by a daily sweep in the API.
- The API prepares the statements it repeats (Npgsql's `Max Auto Prepare`, 50 per connection unless
  the `AiDB` connection string sets it; `Max Auto Prepare=0` turns it off). A prepared `SELECT *`
  breaks if its table changes underneath it, so change the schema of a live database only with the
  apps stopped, as `deploy/vultr/release.sh` does.

Local setup: with PostgreSQL installed, run

```powershell
powershell -ExecutionPolicy Bypass -File database\postgresql\setup-local.ps1
```

It asks for the `postgres` password once, creates a `frontly` login with a random password, creates
`FrontlyDB` owned by it with every table, and writes the connection string into both apps'
`appsettings.Local.json`. Use `-DbHost`, `-Port` or `-AdminUser` for another server. To do it by hand
instead, create a login that may create databases (`CREATE ROLE frontly LOGIN CREATEDB PASSWORD '...'`)
and put the connection strings in each app's `appsettings.Local.json`:

```json
{
  "ConnectionStrings": {
    "AiDB": "Host=localhost;Port=5432;Database=frontly;Username=frontly;Password=...",
    "Master": "Host=localhost;Port=5432;Database=postgres;Username=frontly;Password=..."
  }
}
```

The console needs only `AiDB`. To bring data over from the old SQL Server database, see
[`backend/AiReceptionist.DataTransfer/README.md`](backend/AiReceptionist.DataTransfer/README.md).

## Cache — Redis (optional)

A read-through cache sits in front of SQL for the handful of reads that dominate the load:

| What | Why it is cached | Stale for |
| --- | --- | --- |
| Tenant settings row | Read by every live-call tool, every prompt build, every dashboard load | 5 min, dropped on write |
| Tenant agent settings | Read by every call as it starts and ends | 5 min, dropped on write |
| Platform LiveKit connection | Read on every LiveKit webhook and sync | 5 min, dropped on write |
| Platform prompt wording | Read as every call starts | 5 min, dropped on write |
| Dashboard aggregates | The heaviest query in the app, re-run on every page load | 60 s |
| Sidebar badge counts | Polled once a minute by every open tab | 20 s |
| Minutes used | Polled every 15 s by every open tab | 10 s |

Anything a write can invalidate is invalidated explicitly (`Common/Cache.cs`); the rest is simply
allowed to be a few seconds old, which is cheaper than being clever. Entitlement and suspension
checks are deliberately **not** cached — they decide whether an agent may answer a call, and being
seconds out of date there is a correctness problem, not a latency one.

Set `ConnectionStrings:Redis` (e.g. `localhost:6379,abortConnect=false`) and the cache is Redis,
shared by every instance. Leave it empty — the default — and the same cache runs in process, which
is correct for a single instance and needs nothing installed. Either way a cache failure is not an
outage: every read falls through to SQL and every write failure is logged and ignored.

## Run it

**Backend** (http://localhost:5200, Swagger at `/swagger`):

```powershell
cd backend/AiReceptionist.Api
dotnet run --urls http://localhost:5200
```

**Frontend** (http://localhost:5173, proxies `/api` to the backend):

```powershell
cd frontend
npm install
npm run dev
```

**Super admin console** (http://localhost:5300) — needs the API running:

```powershell
cd backend/AiReceptionist.SuperAdmin
dotnet run --urls http://localhost:5300
```

**Demo login** (seeded automatically): `admin@demo.com` / `Admin123!`

**Super admin login** (seeded automatically): `superadmin@demo.com` / `Super123!`

**Client business accounts** — three worked examples (a towing company, an electrical contractor
and a plumber), each with its own services, price list, knowledge base, agent wording and coverage
areas. Not seeded on startup; created on demand and safe to re-run:

```powershell
dotnet run --project backend/AiReceptionist.Api -- seed-tenants
```

It prints each account's email and password when it creates them. The businesses themselves are in
[`TenantSeeder.cs`](backend/AiReceptionist.Api/Data/TenantSeeder.cs) — change the passwords there,
or in Settings afterwards, before anyone real uses them.

## Hosted test copy (MonsterASP free plan)

> **No longer usable as is.** The app now runs on PostgreSQL, and MonsterASP offers only MSSQL and
> MySQL databases. Use the Vultr setup in `deploy/vultr/`, or a host with PostgreSQL. The steps
> below are kept for reference.

The free plan is one website and one SQL Server database, so the tenant API serves the built
frontend from its own `wwwroot`. The super admin console and the landing page are not deployed.

1. In the MonsterASP control panel, create a website and an MSSQL database. Under the site's
   **Deploy** tab, enable **WebDeploy** and download the publish profile into `deploy/monsterasp/`.
2. Run `deploy/monsterasp/deploy.ps1` once. It creates `deploy/monsterasp/appsettings.Local.json`
   with generated secrets and demo-account passwords. Fill in the database's **local** connection
   string and the site's address.
3. Run it again to build and upload. `-PackageOnly` builds without uploading.

Profiles, the hosted settings and the build output are all git-ignored. Your own
`appsettings.Local.json` is never published. The hosted copy starts with no LiveKit or Stripe key,
so it cannot touch your live agents until you add one on purpose. HTTPS on the free plan needs a
support ticket; until then the browser falls back to plain JSON (WebCrypto needs a secure origin)
and browser notifications are unavailable.

## What's implemented

| SRS section | Status |
|---|---|
| Multi-tenant architecture (§4) | `OrganizationId` on every table; tenant resolved from JWT claim; all queries scoped |
| Auth (§5, §20) | JWT + refresh-token rotation, BCrypt hashing, RBAC roles (SuperAdmin/OrgAdmin/Manager/Receptionist/ReadOnly), login rate limiting, audit logging |
| Dashboard (§6) | Calls today, talk time used vs the plan's included minutes, monthly revenue, call analytics by outcome (7/30 days or 12 months, chart or table), revenue over the year, upcoming closures, busiest hours, answer & AI booking rates, today's appointments |
| Customers (§7) | CRUD, search, returning-customer detection (phone → email → name), customer timeline (§10) |
| Appointments (§8) | Book / cancel / confirm / reschedule with conflict detection, payment status |
| Calendar (§9) | Month view with per-day appointment preview |
| Products & Services (§11–12) | CRUD APIs with pagination; products can be disabled per org |
| Knowledge Base (§13) | CRUD + auto-generated **final AI prompt** (system prompt + business info + services + products + FAQs + policies + hours); core instructions not editable by tenants, only platform-wide from the super admin console |
| AI Agent (§14) | Per-tenant config: voice, language, greeting, phone number, transfer number |
| Call management (§15) | Call log with transcript, recording URL, AI summary, reported by the voice agent; LiveKit webhook endpoint (`POST /api/v1/webhooks/livekit`) |
| Service areas | Per-branch coverage (country, city, radius in miles or the whole city); every address a caller gives is geocoded against them on OpenStreetMap before booking, with nearby landmarks used to confirm the street ([below](#service-areas)) |
| Security (§20) | Standardized response envelope with traceId, exception middleware, CORS restrictions, IP + login rate limiting, audit trail, soft delete, encrypted web-app payloads (below) |
| API standards (§21) | REST, pagination/filtering, Swagger, response compression, health checks (`/health`) |
| Pricing & billing | Tier catalogue with per-customer overrides, Stripe subscriptions + Checkout + billing portal, metered AI minutes with overage carried onto the next invoice, mirrored invoices, customer-facing billing page ([below](#billing-and-stripe)) |

**Not yet wired** (scaffold points exist): SMTP email sending, Redis distributed cache (in-memory rate
limiter used locally), MFA, onboarding wizard UI, Application Insights.

## Encrypted payloads (web app only)

Request and response bodies between the React app and the tenant API are encrypted at the
application layer, on top of TLS.

- **Handshake.** `GET /api/v1/crypto/handshake` returns an RSA-2048 public key. The browser
  generates an AES-256-GCM key, wraps it with RSA-OAEP-SHA256 and trades it at
  `POST /api/v1/crypto/session` for a session id, which it then sends as `X-Enc-Session` on
  every call. One handshake per page load — the client single-flights it.
- **On the wire.** Bodies are `{"enc":"<base64 nonce||ciphertext||tag>"}`. Responses carry
  `X-Enc: 1`. `frontend/src/api/crypto.js` and the axios interceptors in `client.js` do this, so
  pages keep passing and reading plain objects.
- **Session loss.** A restart drops the key pair and every session; the server answers `409` with
  `X-Enc-Renew: 1` and the client re-handshakes and retries once — invisible to the user. Sessions
  are held in memory, so this wants a single instance or sticky sessions until the Redis scaffold
  point is wired.
- **Exempt by path** — always plain JSON: `/api/v1/webhooks/*` (LiveKit signs the raw body, so
  rewriting it would break verification), `/api/v1/ai/tools/*` and `/api/v1/voice/*` (the voice agent),
  `/api/v1/platform/*` (the super admin console), `/api/v1/crypto/*`, `/health` and `/swagger`.
- **Settings** — `Encryption:Enabled` (default true) and `Encryption:Required` (default false).
  With `Required` false, an unencrypted client still works, which keeps Swagger and curl usable;
  set it true to refuse unsealed requests on every non-exempt endpoint.

**What this is worth.** The AES key lives in the browser, so anything that can run script in the
page can read it — this is not a second authentication factor. It keeps payloads out of proxy
logs, browser devtools, disk caches and casual inspection. TLS is still what secures the
connection, and the JWT is still what authorizes the caller.

## Super admin console

A separate ASP.NET Core 10 MVC application (`backend/AiReceptionist.SuperAdmin`, port 5300). There is
no super admin *inside* an organization any more: the platform operator signs in here with a cookie
session, and the tenant app exposes nothing to the `SuperAdmin` role. Signing out, a
new password or a restart of the console ends that session for every copy of the cookie.

- **Dashboard** — every organization's revenue (paid appointments), outstanding balance, call volume
  and missed/transferred split, appointments, customers, users, AI agent state and subscription
  standing. Per-organization detail adds monthly call volume, recent calls and recent appointments.
- **LiveKit** — the platform-wide project URL, API key, API secret and default voice live on one
  screen. Each tenant is either **Connect**-able or, once an agent exists,
  offers only **Re-sync** and **Disconnect**. The rule is enforced server-side, so an organization can
  never end up with a second agent.
- **AI Prompt** — the wording every tenant's receptionist is built from: the general prompt (how it
  talks, the rules it cannot break) and one prompt per call state — finding out what they need,
  finding a time (one version for businesses the customer visits, one for trades that travel to
  them), taking the booking, and an appointment they already have. One text for the whole platform. The agent reads
  it as each call starts, so saving is live: every connected agent uses it from its next call. A
  section left blank falls back to the built-in default in
  `Services/PromptDefaults.cs`, so only genuine overrides are stored and "restore defaults" is a
  matter of clearing the box. The screen also previews the finished prompt for any tenant, with that
  tenant's industry, hours and closures filled in.
- **Pricing** — the tier catalogue: name, price, cycle, the AI minutes included per period and the
  price of each minute beyond them. Creating a tier can create the matching Stripe price in one
  step. Assigning a tier **copies** its numbers onto the organization's subscription, so repricing a
  tier never silently re-bills anyone already on it; any of those numbers can then be overridden for
  one customer. Repricing a tier creates a fresh Stripe price (they are immutable upstream) and
  leaves existing subscribers on the old one until they are deliberately moved. Retiring a tier
  removes it from the catalogue only.
- **Billing** — every organization's plan, minutes used against its allowance, standing and
  collection method on one screen. Payment arrives either through Stripe or by hand, and both land
  in the same payment history. An organization counts as paid while its period plus grace days has
  not lapsed. Accounts can be disabled by hand, or automatically by a sweep that runs every few
  hours (`Platform:AutoSuspendSweepHours`). Paying up — through Stripe or manually — re-enables an
  automatically disabled account; a manual suspension is only ever lifted by hand.
- **Free trial** — each organization's page grants however many free days the operator types. While
  the trial runs the AI agent answers with no plan and no payment; the moment it lapses the agent
  stops — the number is detached, the inbound webhook refuses the call and the live-call tools are
  refused — until a plan is paid for. Granting counts from today, so it replaces whatever is left
  rather than adding to it, and ending one early is a button on the same card. Sign-in is never
  affected, and the customer's billing page counts the days down and says when they have run out.
- **Restricting one agent** — narrower than disabling an account. The organization's agent stops
  taking calls (the agent politely refuses each call as it starts, and its live-call tools are
  refused) while sign-in keeps working, so a customer who has been cut off can still log in, read why
  on their billing page, and settle up.

**Disabling an organization** (`Organizations.IsActive = 0`) is enforced by the tenant API: access
tokens already issued are refused from the next request (every request re-checks the token's
session, user, role and organization), sign-in and token refresh return 403, outstanding refresh
tokens are burned, and the AI agent's live-call tools are refused — so a suspended tenant loses
access, and stops costing money, at once.

Agent creation is *not* reimplemented in the console. It calls the API's platform endpoints
(`/api/v1/platform/livekit/*`), authenticated with the shared `Platform:AdminKey` in an
`X-Platform-Key` header, so the prompt builder and tool definitions stay in one place. Set the same random 32+ character value in both
apps' `appsettings.Local.json` (or `PLATFORM__ADMINKEY`); neither app will start, and the endpoints
return 503, on a missing or placeholder key.

## Billing and Stripe

Money is metered on **AI talk time**. Each call is rounded up to a whole minute — the definition the
tenant dashboard has always used — so the dashboard, the console and the invoice can never disagree
about a number the customer is charged for.

- **Two clocks, deliberately.** A subscription's `CurrentPeriodStart/End` is the *access* window: it
  moves only when a payment is recorded, and the grace period and overdue sweep read it. Usage is
  counted in its own windows, anchored to the end of the last period that closed. Without that split,
  an unpaid customer's minutes would all pile into one window that never closes.
- **Overage is carried, not billed separately.** When a usage window elapses it is totalled into
  `OrganizationUsagePeriods` — allowance, minutes used, minutes over, the rate and the amount — and
  the amount is held on the subscription as pending. When Stripe opens the next invoice
  (`invoice.created`), that amount is attached as its own line, worded so the charge explains
  itself: *"AI minutes over plan: 142 min beyond the 500 included, at 0.12 USD per minute (1 Jul –
  1 Aug 2026)"*. A closed period is never recalculated, so a customer asking about an old charge
  gets the numbers that were actually used.
- **Every route to Stripe asks for the same amount: the plan price plus everything carried over.**
  Checkout puts the carry-over on the payment page as its own line beside the subscription, so the
  customer sees both parts and settles them in one payment; starting a subscription from the console
  adds it first, so the subscription's own first invoice carries it; an emailed invoice sweeps it in.
  Whichever way the money is collected, the periods it covers are settled locally at the same time,
  so the same minutes can never be billed twice.
- **Closing is triggered three ways** — a worker every `Billing:PeriodSweepHours`, the
  `invoice.created` webhook, and opening the billing page — and is idempotent under all of them
  (a unique index on organization + period end). The webhook only adds to a *renewal* invoice that
  is still a draft: a new subscription's first invoice already has the carry-over on it.
- **A plan with 0 included minutes is a flat fee**: usage is still recorded, never charged.

**Customers** see all of this at `/billing` in the tenant app: the next bill itemised with the
reason under each line, minutes used against the allowance, every period that has closed with its
arithmetic spelled out, and their invoices. Two Stripe actions are offered — Checkout to set up
automatic payment, and the Stripe billing portal to change the card — and card details never reach
this application.

**Both ways of getting paid** work per customer. *Subscribe in Stripe* charges a card on file each
cycle; *Email an invoice* raises a one-off Stripe invoice the customer pays by link, sweeping in any
carried-over overage. Neither is required: with no Stripe key at all every screen still works and
payment is recorded by hand, exactly as before.

### Setup

1. Put your Stripe **secret key** in `backend/AiReceptionist.Api/appsettings.Local.json`
   (git-ignored): `{ "Stripe": { "SecretKey": "sk_...", "WebhookSecret": "whsec_..." } }`
   — or set `STRIPE__SECRETKEY` / `STRIPE__WEBHOOKSECRET`.
2. The API must be publicly reachable for Stripe to call back — the same tunnel LiveKit's webhook
   needs (`ngrok http 5200`, or a Cloudflare tunnel).
3. In the Stripe dashboard add an endpoint at `https://<your-public-url>/api/v1/webhooks/stripe`,
   subscribed to `invoice.created`, `invoice.finalized`, `invoice.paid`, `invoice.payment_failed`,
   `checkout.session.completed` and `customer.subscription.*`. Copy its signing secret into
   `Stripe:WebhookSecret`. **Without it every delivery is rejected**, so invoices and payments are
   never mirrored back.
4. Set `Stripe:AppBaseUrl` to where the tenant app is served if it is not the first
   `Cors:AllowedOrigins` entry — it is where Stripe returns the customer after Checkout.
5. In the super admin console: **Pricing → New tier**, tick "Create the matching price in Stripe",
   then open an organization and **Apply tier**.

The webhook endpoint is exempt from payload encryption by path (`/api/v1/webhooks/*`), because
Stripe signs the raw body. Every handler is safe to run twice: event ids are claimed before they
are acted on, and a redelivered paid invoice cannot record a second payment or move the billing
period twice.


## Service areas

A caller who gives an address nobody can serve — one that does not exist, or one an hour outside
the nearest branch — costs a wasted visit that nothing catches until the day. **Settings →
Business → Locations & coverage** is where a business says where it works: one row per branch,
each with a country, a city, and either a radius in miles or "cover the whole city".

With no rows there, nothing is checked and every address is accepted, exactly as before — so this
is invisible to a tenant who does not use it.

- **On the call.** The agent gets a `check_service_area` tool and is told to call it the moment an
  address is given, before a time is agreed. It answers whether the address exists, whether it is
  covered, and often names a landmark within walking distance — "just by the old town hall?" is a
  far better check that the street was heard right than reading a postcode back.
- **The rule is enforced at booking, not by the agent.** `book_appointment` runs the same check
  itself, so a model that skips the tool still cannot book a job nobody can reach. The lookup was
  cached seconds earlier, so this costs nothing on the call.
- **Inside the area** → booked normally.
- **Right city, past the radius** → booked anyway, and the caller is told plainly that a colleague
  will ring back to confirm it. The appointment carries a **Confirm area** chip on the
  Appointments screen. Turning away a customer twenty minutes outside the line, over the phone, is
  the worse outcome.
- **Anywhere else** → not booked. The agent apologises and suggests they find someone local.
- **What is stored.** The caller's own words stay in `Appointments.ServiceAddress`; what
  OpenStreetMap made of them — the resolved place, its coordinates, the branch, the distance and
  any landmarks — is kept beside it in `ServiceLocationJson`, never over it.

### OpenStreetMap

No key and no account. [Nominatim](https://nominatim.openstreetmap.org) geocodes addresses and
backs the city picker; [Overpass](https://overpass-api.de) finds the landmarks. Both are free
services on donated capacity, so `Services/GeocodingService.cs` is built around their usage
policy: server-side only (never the browser — the policy wants one identifiable client, and a
caller's home address should not be sent to a third party from the customer's own machine), one
request per second deployment-wide, an identifying `User-Agent`, hard caching, short timeouts and
no exception that can escape into a live call.

Set `Osm:Contact` to an email or URL you own before any real traffic — it goes in the User-Agent
so they can reach you rather than simply block you. If the map cannot be reached at all, bookings
go through unchecked and are marked `Unverified`: refusing every caller because a free service is
having a bad afternoon is a far worse failure than the occasional unvetted address.

## LiveKit voice integration

The receptionist is a Node worker in `agent/` (see its README), with the platform's side in
`Services/LiveKitService.cs`, `Controllers/VoiceAgentController.cs`, `Controllers/AiToolsController.cs`
and `Controllers/LiveKitWebhookController.cs`:

- **Call config** — `GET /api/v1/voice/agent/{orgId}/config` (or `by-number/config?to=` on a phone
  call) gives the agent the tenant's whole call as it starts: a general prompt in force on every turn,
  plus four stages (`triage` → `scheduling` → `booking`, and `existing_booking`), each with its own
  short prompt and only the tools that stage uses. Nothing is stored on LiveKit, so a tenant's edit is
  live on the very next call. The current time is the last line of the agent's instructions, keeping
  everything before it identical from call to call so the model provider can reuse its cached copy.
- **Connect / Re-sync / Disconnect** — `POST /api/v1/platform/livekit/{orgId}/sync` and `/disconnect`
  (the buttons in the super admin console). Connecting checks the LiveKit credentials and that the
  tenant's call can be built, marks the tenant connected, and routes its number to the agent's dispatch
  rule. The agent answers only for a connected tenant. Tenants themselves get only
  `GET /api/v1/agent/status`, which is read-only.
- **Live-call tools** — during calls the agent invokes `POST /api/v1/ai/tools/{orgId}/...`:
  `lookup_info`, `identify_customer`, `check_availability`, `book_appointment`, `cancel_appointment`,
  `reschedule_appointment`, `check_appointment` — plus `end_call` and `transfer_call` (to the
  configured transfer number). All data comes from the database, so the AI never invents appointments (SRS §19).
- **Call records** — as a call ends the agent posts `POST /api/v1/voice/agent/{orgId}/calls`: length,
  transcript, an AI summary and the recording address. `Services/CallRecorder.cs` stores the call log,
  matches returning customers by phone, and writes customer timeline events. Minutes are summed from
  `CallLogs`.
- **Webhook** — `POST /api/v1/webhooks/livekit` is the net under that report. LiveKit says when a phone
  caller leaves whatever became of the agent, so a crashed worker cannot leave a call off the record and
  unbilled. Either can arrive first; the unique index on `ExternalCallId` keeps it to one row.
- **Transferred-call intent capture** — cold transfers hand the call to a human, so the AI's live
  tools stop firing and anything the human books is invisible to the system. A background worker
  (`Services/CallIntentWorker.cs`) reads the transcript of each **transferred** call with Claude
  (`Services/CallIntentService.cs`) and stores a suggested book/cancel/reschedule action. Staff
  review it on the **Calls** screen and confirm or dismiss — the AI never books off a transfer
  (SRS §19). Requires an Anthropic API key (`Anthropic:ApiKey`); the feature no-ops without one.
  Confirm reuses the same capacity-checked booking path as the live AI tools.
- **Security** — the agent presents the shared `VoiceAgent:Secret` as `X-Agent-Key`, and webhooks are
  verified against the token LiveKit signs with the API secret, which covers a hash of the raw body.

### Setup

1. Create a project at [cloud.livekit.io](https://cloud.livekit.io) and an API key, and put the URL, key
   and secret in **LiveKit** in the super admin console. The agent worker needs the same three, plus
   `VoiceAgent:Secret`, in `agent/.env.local`: see `agent/README.md`, which also covers hosting it.
2. In the super admin console: **LiveKit → Connect** on the organization. **Test call** then opens a
   browser call with its agent.
3. Rent a number in LiveKit Cloud → Telephony → Phone Numbers (US only, and it cannot forward calls to a
   person yet), or attach one from a carrier's SIP trunk.
4. Enter that number on the organization in the super admin console, in E.164 format (`+15551234567`).
   Saving routes it to the agent; a number is never bought automatically, and one number can only serve
   one organization. If the number is not on the LiveKit project, saving says so.
5. In LiveKit Cloud → Settings → Webhooks, point a webhook at
   `https://<your-public-url>/api/v1/webhooks/livekit`.

## Secrets

Never commit real keys. Override via environment variables, e.g. `JWT__SECRET`,
`ConnectionStrings__AiDB`, `LiveKit__ApiSecret`, `Anthropic__ApiKey`, `Smtp__Password`,
`STRIPE__SECRETKEY`, `STRIPE__WEBHOOKSECRET`.
