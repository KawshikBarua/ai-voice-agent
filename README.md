# Frontly SaaS Platform

Multi-tenant SaaS platform that automates inbound phone calls with AI voice agents (Retell AI) and
gives businesses a dashboard for appointments, customers, services, products, knowledge base and calls.
Industry-independent: clinics, plumbers, salons, law firms — any appointment-based business.

Built from the SRS in `Preview.md`; UI design follows the MediApp-style mockup
(soft-teal background, off-white shell, white rounded cards, black pill buttons, yellow promo accents).

## Structure

```
ai-voice-agent/
├─ backend/AiReceptionist.Api/         ASP.NET Core 8 Web API (Dapper + SQL Server + JWT) — the tenant API
├─ backend/AiReceptionist.SuperAdmin/  ASP.NET Core 8 MVC platform console (Razor + cookie auth)
├─ backend/Shared/                     Source files compiled into both server apps (billing schema, entities, cycle maths)
├─ frontend/                           React + Vite (Router, Zustand, React Query, Tailwind v4, Framer Motion)
└─ database/                           SQL scripts for the AiDB database (also run automatically at startup)
```

Both server applications share one database. The tenant API owns the tenant schema; the super
admin console owns the platform tables (`database/03_platform.sql`).

The billing tables are the exception: both applications write them — the console owns tiers and
manual payments, the API owns Stripe and the usage rollup — so their DDL and the types over it live
in `backend/Shared/` and are compiled into both, rather than being duplicated in two initializers
that could drift. Either app can create them, so the two can still start in any order.

## Database — AiDB

The platform uses a SQL Server database named **AiDB** (as requested, instead of LiveDb).

- On startup the API **creates AiDB automatically** (plus schema + demo seed data) if it doesn't exist.
- Manual alternative: run `database/01_create_database.sql` then `database/02_schema.sql`.
- Every tenant table carries `OrganizationId` (strict tenant isolation) and uses soft delete.

Connection string is in `backend/AiReceptionist.Api/appsettings.json`
(defaults to `localhost\SQLEXPRESS` with Windows auth).

## Cache — Redis (optional)

A read-through cache sits in front of SQL for the handful of reads that dominate the load:

| What | Why it is cached | Stale for |
| --- | --- | --- |
| Tenant settings row | Read by every live-call tool, every prompt build, every dashboard load | 5 min, dropped on write |
| Retell agent linkage | Read by every webhook and every sync pass | 5 min, dropped on write |
| Platform Retell connection | Read before every outbound Retell call | 5 min, dropped on write |
| Platform prompt wording | Read by every agent sync — every connected tenant on each restart | 5 min, dropped on write |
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

The free plan is one website and one SQL Server database, so the tenant API serves the built
frontend from its own `wwwroot`. The super admin console and the landing page are not deployed.

1. In the MonsterASP control panel, create a website and an MSSQL database. Under the site's
   **Deploy** tab, enable **WebDeploy** and download the publish profile into `deploy/monsterasp/`.
2. Run `deploy/monsterasp/deploy.ps1` once. It creates `deploy/monsterasp/appsettings.Local.json`
   with generated secrets and demo-account passwords. Fill in the database's **local** connection
   string and the site's address.
3. Run it again to build and upload. `-PackageOnly` builds without uploading.

Profiles, the hosted settings and the build output are all git-ignored. Your own
`appsettings.Local.json` is never published. The hosted copy starts with no Retell or Stripe key,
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
| AI Agent (§14) | Per-tenant config: voice, language, greeting, transfer number, Retell agent id |
| Call management (§15) | Call log with transcript, recording URL, AI summary; Retell webhook endpoint (`POST /api/v1/webhooks/retell`) |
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
- **Exempt by path** — always plain JSON: `/api/v1/webhooks/*` and `/api/v1/ai/tools/*` (Retell
  signs the raw body with `X-Retell-Signature`, so rewriting it would break verification),
  `/api/v1/platform/*` (the super admin console), `/api/v1/crypto/*`, `/health` and `/swagger`.
- **Settings** — `Encryption:Enabled` (default true) and `Encryption:Required` (default false).
  With `Required` false, an unencrypted client still works, which keeps Swagger and curl usable;
  set it true to refuse unsealed requests on every non-exempt endpoint.

**What this is worth.** The AES key lives in the browser, so anything that can run script in the
page can read it — this is not a second authentication factor. It keeps payloads out of proxy
logs, browser devtools, disk caches and casual inspection. TLS is still what secures the
connection, and the JWT is still what authorizes the caller.

## Super admin console

A separate ASP.NET Core 8 MVC application (`backend/AiReceptionist.SuperAdmin`, port 5300). There is
no super admin *inside* an organization any more: the platform operator signs in here with a cookie
session, and the tenant app exposes nothing to the `SuperAdmin` role.

- **Dashboard** — every organization's revenue (paid appointments), outstanding balance, call volume
  and missed/transferred split, appointments, customers, users, AI agent state and subscription
  standing. Per-organization detail adds monthly call volume, recent calls and recent appointments.
- **Retell AI** — the platform-wide API key, base URL, webhook URL, default voice and signature
  verification live on one screen. Each tenant is either **Connect**-able or, once an agent exists,
  offers only **Re-sync** and **Disconnect**. The rule is enforced server-side, so an organization can
  never end up with a second agent.
- **AI Prompt** — the wording every tenant's receptionist is built from: the general prompt (how it
  talks, the rules it cannot break) and one prompt per call state — finding out what they need,
  finding a time (one version for businesses the customer visits, one for trades that travel to
  them), taking the booking, and an appointment they already have. One text for the whole platform. Saving stores
  it and touches nothing on Retell: a connected agent keeps the prompt it was built with until it is
  re-synced, so a rollout stays a deliberate, per-organization act. A section left blank falls back to the built-in default in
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
  taking calls (its number is detached from Retell and its live-call tools are refused) while
  sign-in keeps working, so a customer who has been cut off can still log in, read why on their
  billing page, and settle up. Ordinary tenant edits queue an agent re-sync, which deliberately
  skips re-attaching the number while a restriction is in force.

**Disabling an organization** (`Organizations.IsActive = 0`) is enforced by the tenant API: sign-in
and token refresh return 403, outstanding refresh tokens are burned, and the AI agent's live-call
tools are refused — so a suspended tenant stops costing money within one access-token lifetime.

Agent creation is *not* reimplemented in the console. It calls the API's platform endpoints
(`/api/v1/platform/retell/*`), authenticated with the shared `Platform:AdminKey` in an
`X-Platform-Key` header, so the prompt builder and tool definitions stay in one place and cannot
drift from the API's background re-sync worker. Set the same random 32+ character value in both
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
2. The API must be publicly reachable for Stripe to call back — the same tunnel Retell already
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

## Retell AI integration

Fully implemented in `Services/RetellService.cs`, `Controllers/RetellController.cs`,
`Controllers/AiToolsController.cs` and `Controllers/RetellWebhookController.cs`:

- **Agent sync** — `POST /api/v1/platform/retell/{orgId}/sync` (the *Connect* / *Re-sync* buttons in
  the super admin console) creates or updates the tenant's Retell LLM and Agent (voice, language,
  webhook). The LLM is **multi-prompt**: a general prompt in force on every turn, plus four states
  (`triage` → `scheduling` → `booking`, and `existing_booking`), each with its own short prompt and
  only the tools that stage uses — so the model reads less and chooses between fewer tools on every
  turn. The per-call clock is the last line of the general prompt, keeping everything before it
  identical from call to call so the model provider can reuse its cached copy. Subsequent knowledge-base / service /
  product / settings changes re-sync automatically via a background worker. Tenants themselves get
  only `GET /api/v1/retell/status`, which is read-only.
- **Live-call tools** — during calls the agent invokes `POST /api/v1/ai/tools/{orgId}/...`:
  `identify_customer`, `check_availability`, `book_appointment`, `cancel_appointment`,
  `reschedule_appointment`, `check_appointment` — plus Retell's built-in `end_call` and
  `transfer_call` (to the configured transfer number). All data comes from AiDB, so the AI never
  invents appointments (SRS §19). There is **no pricing tool**: the service and product catalogues
  are uploaded as knowledge-base documents on every sync, so the agent answers a price question from
  context instead of pausing the call for a round-trip. Prices therefore reflect the last sync —
  fine for prices, worth knowing for stock counts.
- **Webhook** — `POST /api/v1/webhooks/retell` handles `call_ended` / `call_analyzed`: stores the call
  log, transcript, recording URL and AI summary, matches returning customers by phone, and writes
  customer timeline events. Tenant is resolved from the payload's `agent_id`.
- **Automatic call backfill** — `Services/CallBackfillWorker.cs` runs the same import the *Sync*
  button runs, for every connected tenant, every `Retell:CallSyncMinutes` minutes (default 5) and
  once at startup. It exists because minutes are summed from `CallLogs`: until a call has a row,
  neither it nor its minutes exist anywhere in the product, so a webhook that never arrived — a
  rotated tunnel URL, a restart mid-call, a delivery Retell gave up on — left the dashboard looking
  frozen until somebody pressed Sync by hand. Calls already stored are skipped, so a quiet period
  costs one Retell call per tenant and no writes.
- **Transferred-call intent capture** — cold transfers hand the call to a human, so the AI's live
  tools stop firing and anything the human books is invisible to the system. A background worker
  (`Services/CallIntentWorker.cs`) reads the transcript of each **transferred** call with Claude
  (`Services/CallIntentService.cs`) and stores a suggested book/cancel/reschedule action. Staff
  review it on the **Calls** screen and confirm or dismiss — the AI never books off a transfer
  (SRS §19). Requires an Anthropic API key (`Anthropic:ApiKey`); the feature no-ops without one.
  Confirm reuses the same capacity-checked booking path as the live AI tools.
- **Security** — webhook and tool requests are verified with `X-Retell-Signature`
  (HMAC-SHA256 of the raw body keyed with the API key).

### Setup

1. Put your Retell API key in `backend/AiReceptionist.Api/appsettings.Local.json` (git-ignored):
   `{ "Retell": { "ApiKey": "key_...", "WebhookBaseUrl": "" } }`
2. Expose the API publicly (Retell rejects localhost URLs): `ngrok http 5200` or
   `cloudflared tunnel --url http://localhost:5200`, then set `WebhookBaseUrl` to the public URL
   and restart the API.
3. In the super admin console: **Retell AI → Connect** on the organization.
4. Buy or import a phone number in the Retell dashboard (or skip this and use the dashboard's
   web test-call feature without a number).
5. Enter that number in **Settings → AI Agent → Retell phone number**, in E.164 format
   (`+15551234567`). Each sync points it at this tenant's agent, so inbound calls are answered;
   a number is never bought automatically, and one number can only serve one organization.
   If the number is not on the Retell account the sync says so and the agent is left untouched.

## Secrets

Never commit real keys. Override via environment variables, e.g. `JWT__SECRET`,
`ConnectionStrings__AiDB`, `Retell__ApiKey`, `Anthropic__ApiKey`, `Smtp__Password`,
`STRIPE__SECRETKEY`, `STRIPE__WEBHOOKSECRET`.
