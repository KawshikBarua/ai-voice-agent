# Frontly voice agent (LiveKit)

The AI receptionist. LiveKit dispatches this worker into a room for each call. It asks the Frontly API
for that tenant's call — prompt, stages, tools, voice, greeting, and whether the account may take calls —
and answers it. Its tools call the API's `/api/v1/ai/tools/{orgId}/{name}` endpoints, and it reports each
finished call to the API: length, transcript, an AI summary and the recording.

Nothing about a tenant lives here: the stages and tools come from `CallFlowBuilder` in the API.

## Setup

1. Create a project at [cloud.livekit.io](https://cloud.livekit.io) (the free Build plan is enough for
   development) and create an API key under **Settings → Keys**.
2. Fill in `agent/.env.local` (copied from `.env.example`; the agent secret is already there):
   `LIVEKIT_URL`, `LIVEKIT_API_KEY`, `LIVEKIT_API_SECRET`.
3. Put the same three in the super admin console under **LiveKit**. (`scripts/set-livekit-keys.ps1`
   writes them to `.env.local` and the API's `appsettings.Local.json`, which seed a new database.)
4. Install and start the worker. Node 24 or later runs the TypeScript directly:

   ```bash
   npm install
   npm run dev
   ```

The worker connects out to LiveKit, so no tunnel is needed; it reaches the API at
`FRONTLY_API_BASE_URL` (`http://localhost:5200` while developing).

## Test call from a browser

With the API and the worker running, press **Test call** on a connected organization in the super admin
console (**LiveKit**). LiveKit Meet opens and joins a room with your microphone, and the agent answers as
that organization. The link is good for 30 minutes.

## Phone calls

One dispatch rule puts each call in a `call-…` room with the agent. The agent finds the tenant by the
number dialled, matched against the phone number set for the organization in the super admin console.
Saving a number there routes it to the rule, for a number rented from LiveKit or one on a SIP trunk.

**A LiveKit number** (US only, cannot forward a call to a person yet): rent it in LiveKit Cloud →
Telephony → Phone Numbers, or with `node scripts/setup-telephony.ts --search [area code]` and
`--rent +15551234567`. Renting costs money.

**A number from a carrier**, which can transfer calls: for Twilio, Elastic SIP Trunking → a trunk whose
Origination URI is this project's SIP URI (LiveKit Cloud → Settings → Project) followed by
`;transport=tcp`, with the number attached to it. Turn on Call Transfer (SIP REFER) and PSTN transfer,
and restrict the trunk to Twilio's IP addresses. Add the number to LiveKit with
`node scripts/setup-telephony.ts +15551234567`.

`node scripts/setup-telephony.ts --show` lists what is set up. Safe to run again.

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

## Call records

The worker reports each call to the API as it starts and every 30 seconds while it lasts, so the call
shows as in progress and its minutes count while it runs. As the call ends, it sends the full report.
If the API hears nothing about a call for two minutes, it closes the call at the length last reported, so
a call is still billed when its final report is lost. LiveKit's webhook is a second net: point one at
`https://<your-public-url>/api/v1/webhooks/livekit` in LiveKit Cloud → Settings → Webhooks, and a phone
call is still recorded and billed if the worker is lost mid-call.

Recordings are kept when `RECORDING_S3_*` and `RECORDING_PUBLIC_URL` are set in `.env.local` (see
`.env.example`); the Calls screen plays them from that address. Without them a call still gets its
transcript and summary. Check what your callers must be told before turning recording on.

## Keeping it running on this PC

The worker is only listed under the agent's name in LiveKit while it is connected: when the PC restarts
it is gone, and a phone call rings into silence until it is started again. To have it start by itself
whenever you log in to Windows, run once:

```powershell
.\scripts\autostart.ps1
```

That registers the scheduled task "Frontly voice agent" (no administrator rights needed), which runs
`scripts/run-worker.ts` with no window. It starts the worker in dev mode, starts it again if it ever exits,
and writes its output to `logs/worker.log`. While it runs there is no need for `npm run dev`.
`.\scripts\autostart.ps1 -Stop` stops it until the next log-in, `-Start` starts it again, and `-Remove`
deletes the task. Calls are only answered while you are logged in, the PC is awake, and the API is running.

## Running it for real

The worker has to run all the time, on a host that can run Node 24: a call rings nobody while it is down.
`npm start` runs it in production mode, where it stops taking new calls once the machine is over 70% CPU.
A `Dockerfile` is included for hosts that take one, LiveKit Cloud's agent hosting among them; give it the
variables from `.env.example` in that host's own settings, with `FRONTLY_API_BASE_URL` set to the API's
public address and `DEFAULT_ORG_ID` left empty.

LiveKit suggests 4 cores and 8 GB per worker for 10–25 calls at once. Give the worker the machine to itself:
on a desktop that was busy with other work, calls were left with no agent at as few as three at once.

## How a call sounds

- **Voice.** The API picks the speech model (`LiveKit:Tts`). The default is `deepgram/aura-2`, the
  cheapest natural voice; speech is the largest cost of a call. `cartesia/sonic-3` costs about 1.5 cents
  more per call minute and turns on expressive mode, where the agent can sound warm, sorry or pleased;
  each tenant's voice then maps to a Cartesia voice of the same gender (Athena → Katie, Thalia →
  Jacqueline, Andromeda → Brooke, Odysseus → Jameson).
- **While a tool runs.** If a lookup or booking takes more than about a third of a second, the agent says
  a short hold line ("Let me see what we've got") and, past four seconds, thanks the caller for waiting.
  The tool's `whileWaiting` phrase is used when it has one. A soft keyboard sound plays underneath
  while the agent is thinking; `THINKING_SOUND=off` turns it off.
- **Ending the call.** The agent only hangs up once the caller has said they are done or goodbye, and
  always says goodbye first. A caller who goes quiet is asked whether they are still there before the
  call is closed. A call ends after 10 minutes (`MAX_CALL_MINUTES`): a minute before, the agent is told
  to wrap up, and at the limit it finishes its sentence, says the call has reached its time limit, and
  hangs up. If the speech or language service fails mid-call, the caller hears an apology instead
  of silence.
- **Speed.** Replies are drafted while the caller is finishing (preemptive generation; the draft is only
  spoken once their turn ends), turn-taking adapts to the caller's pace, and Gemini runs with low
  reasoning effort. If the language model is slow or down, the agent switches to `BACKUP_LLM` for that reply.
- **Cost.** The prompt is re-sent on every reply, so it is kept short (`PromptDefaults.cs` in the API),
  replies are one or two sentences, and a stage change produces one reply rather than two.
