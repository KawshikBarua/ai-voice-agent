// A live, text-only call to the LiveKit agent, for checking the whole path once the LiveKit keys are
// in place and both the API and `npm run dev` are running:
//
//   node scripts/live-call-test.ts [orgId]
//   node scripts/live-call-test.ts --as-phone <dialled number> [caller number]
//
// Joins a test room the way a browser would (token from the API's test-session endpoint), prints
// the agent's spoken replies from its transcription stream, and types caller messages on the
// lk.chat topic, which the agent takes as the caller's words. That exercises dispatch, the config
// fetch, the LLM, tools and stage handoffs for real. It stops short of booking anything.
//
// --as-phone joins the way a phone call does instead: no organization in the dispatch, and the
// sip.trunkPhoneNumber / sip.phoneNumber attributes a SIP caller carries, so the agent has to find
// the tenant by the number dialled. Everything but the carrier.

import { type Participant, ParticipantKind, Room, RoomEvent } from '@livekit/rtc-node';
import { AccessToken, RoomAgentDispatch, RoomConfiguration } from 'livekit-server-sdk';
import { readFileSync } from 'node:fs';

process.loadEnvFile(new URL('../.env.local', import.meta.url));
const apiBase = (process.env.FRONTLY_API_BASE_URL ?? 'http://localhost:5200').replace(/\/+$/, '');
const phoneArg = process.argv.indexOf('--as-phone');

async function testSession(): Promise<{ url: string; token: string; room: string }> {
  const orgId = Number(process.argv[2] ?? process.env.DEFAULT_ORG_ID ?? 1);
  const apiSettings = JSON.parse(
    readFileSync(new URL('../../backend/AiReceptionist.Api/appsettings.Local.json', import.meta.url), 'utf8').replace(/^﻿/, ''),
  );
  const created = await fetch(`${apiBase}/api/v1/voice/test-session/${orgId}`, {
    method: 'POST',
    headers: { 'X-Platform-Key': apiSettings.Platform.AdminKey },
  });
  if (!created.ok) throw new Error(`test-session failed: ${created.status} ${await created.text()}`);
  return ((await created.json()) as { data: { url: string; token: string; room: string } }).data;
}

async function phoneSession(dialed: string, caller: string): Promise<{ url: string; token: string; room: string }> {
  const room = `call-test-${Date.now()}`;
  const token = new AccessToken(process.env.LIVEKIT_API_KEY, process.env.LIVEKIT_API_SECRET, {
    identity: `phone-${Date.now()}`,
    name: 'Phone test caller',
    ttl: '10m',
    attributes: { 'sip.trunkPhoneNumber': dialed, 'sip.phoneNumber': caller },
  });
  token.addGrant({ room, roomJoin: true, canPublish: true, canSubscribe: true, canPublishData: true });
  token.roomConfig = new RoomConfiguration({
    agents: [new RoomAgentDispatch({ agentName: process.env.AGENT_NAME || 'frontly-receptionist' })],
  });
  return { url: process.env.LIVEKIT_URL!, token: await token.toJwt(), room };
}

const data = phoneArg >= 0
  ? await phoneSession(process.argv[phoneArg + 1]!, process.argv[phoneArg + 2] ?? '+15550101010')
  : await testSession();
console.log(`room ${data.room}`);

const room = new Room();
const started = Date.now();
const t = () => `${((Date.now() - started) / 1000).toFixed(1).padStart(5)}s`;
let agentJoined = false;
let disconnected = false;
// The agent publishes what it is doing as the lk.agent.state attribute: listening, thinking, speaking.
let agentState = 'initializing';

const watchAgent = (participant: Participant) => {
  agentJoined = true;
  agentState = participant.attributes['lk.agent.state'] ?? agentState;
  console.log(`${t()} agent joined (${participant.identity})`);
};
room.on(RoomEvent.ParticipantConnected, (participant) => {
  if (participant.kind === ParticipantKind.AGENT) watchAgent(participant);
});
room.on(RoomEvent.ParticipantAttributesChanged, (changed, participant) => {
  if (participant.kind === ParticipantKind.AGENT && changed['lk.agent.state']) agentState = changed['lk.agent.state'];
});
room.on(RoomEvent.Disconnected, (reason) => {
  disconnected = true;
  console.log(`${t()} disconnected (${reason})`);
});
room.registerTextStreamHandler('lk.transcription', async (reader, sender) => {
  const text = (await reader.readAll()).trim();
  if (text && sender.identity !== room.localParticipant?.identity) console.log(`${t()} AGENT : ${text}`);
});

await room.connect(data.url, data.token, { autoSubscribe: true, dynacast: false });
console.log(`${t()} connected as ${room.localParticipant!.identity}`);
for (const participant of room.remoteParticipants.values())
  if (participant.kind === ParticipantKind.AGENT) watchAgent(participant);

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));
const until = async (done: () => boolean, ms: number) => {
  const end = Date.now() + ms;
  while (!done() && Date.now() < end) await sleep(200);
  return done();
};
// A reply is over once the agent has started on it and is back to listening, and stays there.
const replyDone = async (max: number) => {
  const end = Date.now() + max;
  await until(() => agentState !== 'listening' || disconnected, 8000);
  let listeningSince = 0;
  while (Date.now() < end && !disconnected) {
    if (agentState === 'listening') {
      listeningSince ||= Date.now();
      if (Date.now() - listeningSince > 1500) return true;
    } else listeningSince = 0;
    await sleep(200);
  }
  return disconnected;
};

if (!(await until(() => agentJoined, 30_000))) {
  console.log('FAIL: no agent joined within 30s — is `npm run dev` running, with the same AGENT_NAME as LiveKit:AgentName?');
  await room.disconnect();
  process.exit(1);
}
await replyDone(30_000); // the greeting

const say = async (text: string) => {
  if (disconnected) return;
  console.log(`${t()} CALLER: ${text}`);
  await room.localParticipant!.sendText(text, { topic: 'lk.chat' });
  if (!(await replyDone(60_000))) console.log(`${t()} (still replying after 60s)`);
};

await say('Hi, what are your opening hours on weekdays?');
await say("I'd like to book a general checkup for next Monday, please. What times do you have?");
await say("Actually, that's all for now. Thanks, goodbye.");

await until(() => disconnected, 20_000);
console.log(disconnected ? `${t()} the agent ended the call` : `${t()} the agent did not hang up; leaving`);
if (!disconnected) await room.disconnect();
process.exit(0);
