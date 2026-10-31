// A live, text-only call to the LiveKit agent, for checking the whole path once the LiveKit keys are
// in place and both the API and `npm run dev` are running:
//
//   node scripts/live-call-test.ts [orgId]
//
// Joins a test room the way a browser would (token from the API's test-session endpoint), prints
// the agent's spoken replies from its transcription stream, and types caller messages on the
// lk.chat topic, which the agent takes as the caller's words. That exercises dispatch, the config
// fetch, the LLM, tools and stage handoffs for real. It stops short of booking anything.

import { ParticipantKind, Room, RoomEvent } from '@livekit/rtc-node';
import { readFileSync } from 'node:fs';

process.loadEnvFile(new URL('../.env.local', import.meta.url));
const orgId = Number(process.argv[2] ?? process.env.DEFAULT_ORG_ID ?? 1);
const apiBase = (process.env.FRONTLY_API_BASE_URL ?? 'http://localhost:5200').replace(/\/+$/, '');
const apiSettings = JSON.parse(
  readFileSync(new URL('../../backend/AiReceptionist.Api/appsettings.Local.json', import.meta.url), 'utf8').replace(/^﻿/, ''),
);

const created = await fetch(`${apiBase}/api/v1/voice/test-session/${orgId}`, {
  method: 'POST',
  headers: { 'X-Platform-Key': apiSettings.Platform.AdminKey },
});
if (!created.ok) throw new Error(`test-session failed: ${created.status} ${await created.text()}`);
const { data } = (await created.json()) as { data: { url: string; token: string; room: string } };
console.log(`room ${data.room}`);

const room = new Room();
const started = Date.now();
const t = () => `${((Date.now() - started) / 1000).toFixed(1).padStart(5)}s`;
let lastAgentText = Date.now();
let agentJoined = false;
let disconnected = false;

room.on(RoomEvent.ParticipantConnected, (participant) => {
  if (participant.kind === ParticipantKind.AGENT) {
    agentJoined = true;
    console.log(`${t()} agent joined (${participant.identity})`);
  }
});
room.on(RoomEvent.Disconnected, (reason) => {
  disconnected = true;
  console.log(`${t()} disconnected (${reason})`);
});
room.registerTextStreamHandler('lk.transcription', async (reader, sender) => {
  const text = (await reader.readAll()).trim();
  if (!text) return;
  lastAgentText = Date.now();
  console.log(`${t()} ${sender.identity === room.localParticipant?.identity ? 'CALLER' : 'AGENT '}: ${text}`);
});

await room.connect(data.url, data.token, { autoSubscribe: true, dynacast: false });
console.log(`${t()} connected as ${room.localParticipant!.identity}`);

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));
const until = async (done: () => boolean, ms: number) => {
  const end = Date.now() + ms;
  while (!done() && Date.now() < end) await sleep(200);
  return done();
};
// The agent has finished a reply once its transcription has been quiet for a while.
const quietFor = async (ms: number, max: number) => {
  const end = Date.now() + max;
  await sleep(1500);
  while (Date.now() < end && Date.now() - lastAgentText < ms) await sleep(250);
};

if (!(await until(() => agentJoined, 30_000))) {
  console.log('FAIL: no agent joined within 30s — is `npm run dev` running, with the same AGENT_NAME as LiveKit:AgentName?');
  await room.disconnect();
  process.exit(1);
}
await quietFor(4000, 20_000); // the greeting

const say = async (text: string) => {
  if (disconnected) return;
  console.log(`${t()} CALLER: ${text}`);
  await room.localParticipant!.sendText(text, { topic: 'lk.chat' });
  await quietFor(5000, 40_000);
};

await say('Hi, what are your opening hours on weekdays?');
await say("I'd like to book a general checkup for next Monday, please.");
await say("Actually, that's all for now. Thanks, goodbye.");

await until(() => disconnected, 15_000);
console.log(disconnected ? `${t()} the agent ended the call` : `${t()} the agent did not hang up; leaving`);
if (!disconnected) await room.disconnect();
process.exit(0);
