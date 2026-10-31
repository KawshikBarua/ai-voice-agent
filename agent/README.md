# Frontly voice agent (LiveKit)

The AI receptionist on LiveKit, replacing Retell. LiveKit dispatches this worker into a room for each
call. It asks the Frontly API for that tenant's call — prompt, stages, tools, voice, greeting, and
whether the account may take calls — and answers it. Its tools call the same
`/api/v1/ai/tools/{orgId}/{name}` endpoints Retell's agents use.

Nothing about a tenant lives here: the stages and tools come from `CallFlowBuilder` in the API, so
Retell and LiveKit agents run the same call while tenants move across.

## Setup

1. Create a project at [cloud.livekit.io](https://cloud.livekit.io) (the free Build plan is enough for
   development) and create an API key under **Settings → Keys**.
2. Fill in `agent/.env.local` (copied from `.env.example`; the agent secret is already there):
   `LIVEKIT_URL`, `LIVEKIT_API_KEY`, `LIVEKIT_API_SECRET`.
3. Put the same three in `backend/AiReceptionist.Api/appsettings.Local.json` under `LiveKit`
   (`Url`, `ApiKey`, `ApiSecret`). The API only uses them to mint test-call tokens.
4. Install and start the worker. Node 24 or later runs the TypeScript directly:

   ```bash
   npm install
   npm run dev
   ```

The worker connects out to LiveKit, so no tunnel is needed; it reaches the API at
`FRONTLY_API_BASE_URL` (`http://localhost:5200` while developing).

## Test call from a browser

With the API and the worker running, ask the API for a test session (platform-only, so it needs the
`X-Platform-Key` from the API's `appsettings.Local.json`):

```powershell
$key = (Get-Content ..\backend\AiReceptionist.Api\appsettings.Local.json | ConvertFrom-Json).Platform.AdminKey
(Invoke-RestMethod -Method Post http://localhost:5200/api/v1/voice/test-session/1 -Headers @{ 'X-Platform-Key' = $key }).data.joinUrl
```

Open the printed link: LiveKit Meet joins the room with your microphone, and the agent answers as
that organization (here, organization 1). The link is good for 30 minutes.

## Phone calls

One LiveKit inbound trunk takes every Frontly number, and one dispatch rule puts each call in a
`call-…` room with the agent. The agent finds the tenant by the number dialled, matched against the
phone number set for the organization in the super admin console.

1. In the carrier, point the number at LiveKit. For Twilio: Elastic SIP Trunking → a trunk whose
   Origination URI is this project's SIP URI (LiveKit Cloud → Settings → Project) followed by
   `;transport=tcp`, with the number attached to it. Turn on Call Transfer (SIP REFER) and PSTN
   transfer so the agent can hand callers to a person.
2. Add the number to LiveKit: `node scripts/setup-telephony.ts +15551234567` (`--show` lists what
   is set up). Safe to run again.
3. In the API, list the tenant in `VoiceAgent:LiveKitOrgs` (so Retell stops claiming its number)
   and set the number on the organization in the super admin console.

`npm run live-test -- --as-phone +15551234567` checks all of it but the carrier: it joins the way a
phone call does, with no organization named, so the agent has to find the tenant by the number.

A caller who goes quiet is asked once whether they are still there, and the call ends if the
silence goes on; silence straight after the agent's goodbye ends it at once.

## Checks

```bash
npm run typecheck
npm test
```

With the keys in place and both the API and `npm run dev` running, `npm run live-test` makes a real
text-only call to organization 1 (or `npm run live-test -- 15`): it prints the greeting, asks about
opening hours, asks to book, then says goodbye, so dispatch, tools and stage handoffs are all
exercised. It never books anything.

`scripts/set-livekit-keys.ps1` writes the LiveKit URL, key and secret into both `.env.local` and the
API's `appsettings.Local.json`, prompting for each.

## Not yet (later phases)

- Phone numbers: SIP trunk and dispatch rule, the number deciding the tenant.
- Call records: transcript, length, recording and summary sent to the API when a call ends, with
  LiveKit webhooks as the safety net for billing minutes.
- Filler lines while slow tools run (`whileWaiting` in the config is not used yet).
