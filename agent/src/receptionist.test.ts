import { llm } from '@livekit/agents';
import assert from 'node:assert/strict';
import { afterEach, test } from 'node:test';
import type { AgentConfig, ToolConfig } from './frontly.ts';
import { type CallControls, createStageAgent, enterStage } from './receptionist.ts';

const custom = (name: string): ToolConfig => ({
  kind: 'custom',
  name,
  description: `The ${name} tool.`,
  parameters: { type: 'object', properties: { question: { type: 'string', description: 'What they asked' } }, required: [] },
});

// The shape GET /api/v1/voice/agent/{orgId}/config returns, cut down to what the agent reads.
const config: AgentConfig = {
  organizationId: 7,
  organizationName: 'Test Clinic',
  timezone: 'America/New_York',
  localTime: 'Friday 30 October 2026 at 09:00 (America/New_York)',
  allowed: true,
  greeting: 'Thanks for calling Test Clinic.',
  language: 'en-US',
  models: { stt: 'deepgram/nova-3', llm: 'google/gemini-3-flash', tts: 'deepgram/aura-2', voice: 'athena' },
  generalPrompt: 'GENERAL',
  startStage: 'triage',
  generalTools: [
    custom('lookup_info'),
    { kind: 'end_call', name: 'end_call', description: 'End the call.' },
    { kind: 'transfer_call', name: 'transfer_to_human', description: 'Transfer.', transferTo: '+15550009999' },
  ],
  stages: [
    { name: 'triage', prompt: 'TRIAGE', tools: [], edges: [{ to: 'scheduling', when: 'New booking.' }, { to: 'existing_booking', when: 'Existing booking.' }] },
    { name: 'scheduling', prompt: 'SCHEDULING', tools: [custom('check_availability')], edges: [{ to: 'booking', when: 'Time agreed.' }] },
    { name: 'booking', prompt: 'BOOKING', tools: [custom('book_appointment')], edges: [{ to: 'scheduling', when: 'Different time.' }] },
    { name: 'existing_booking', prompt: 'EXISTING', tools: [custom('check_appointment')], edges: [{ to: 'scheduling', when: 'Another booking.' }] },
  ],
};

let ended = 0;
const controls: CallControls = {
  transferred: false,
  heldAtMs: 0,
  handedOverAtMs: 0,
  call: { orgId: 7, callId: 'room-1', fromNumber: '+15550001111' },
  endCall: () => void ended++,
  transfer: async (to) => `transferred to ${to}`,
};

// The run context a tool receives: the session's current agent, its conversation, and a voice that
// says nothing (the hold-line tests below record what it says).
const runOptions = (agent: unknown) =>
  ({
    ctx: { session: { currentAgent: agent, history: { items: [] }, say: () => undefined } },
    toolCallId: 'call-1',
    abortSignal: new AbortController().signal,
  }) as never;

const realFetch = globalThis.fetch;
afterEach(() => {
  globalThis.fetch = realFetch;
});

test('each stage offers the general tools, its own, and one handoff per edge', () => {
  const general = ['lookup_info', 'end_call', 'transfer_to_human'];
  const expected: Record<string, string[]> = {
    triage: [...general, 'go_to_scheduling', 'go_to_existing_booking'],
    scheduling: [...general, 'check_availability', 'go_to_booking'],
    booking: [...general, 'book_appointment', 'go_to_scheduling'],
    existing_booking: [...general, 'check_appointment', 'go_to_scheduling'],
  };
  for (const [stage, names] of Object.entries(expected)) {
    const agent = createStageAgent(config, stage, controls);
    assert.deepEqual(Object.keys(agent.toolCtx.functionTools).sort(), [...names].sort(), stage);
  }
});

test('instructions are the general prompt, then the stage prompt, the time, and how to end the call', () => {
  const agent = createStageAgent(config, 'scheduling', controls);
  assert.equal(agent.instructions,
    `GENERAL\n\nSCHEDULING\n\nIt is now ${config.localTime}.\n\n` +
    'When the caller has nothing more and you say goodbye, call end_call in that same turn. ' +
    'Only end the call once the caller has said they need nothing else, or has said goodbye.');
});

test('a stage the config does not have is an error rather than an agent with no prompt', () => {
  assert.throws(() => createStageAgent(config, 'nowhere', controls), /no stage named 'nowhere'/);
});

test('a handoff moves to the next stage and carries the conversation with it', async () => {
  const triage = createStageAgent(config, 'triage', controls);
  const result = (await triage.toolCtx.functionTools['go_to_scheduling']!.execute({}, runOptions(triage))) as {
    agent: { toolCtx: { functionTools: Record<string, unknown> }; instructions: string };
    returns?: unknown;
  };
  assert.ok('check_availability' in result.agent.toolCtx.functionTools);
  assert.match(result.agent.instructions, /SCHEDULING/);
  // Anything returned here is answered by the stage being left, before the new stage answers again.
  assert.equal(result.returns, undefined);
});

test('a custom tool posts its request to the Frontly API with the agent key', async () => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test/';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  const sent: { url: string; init: RequestInit }[] = [];
  globalThis.fetch = async (url, init) => {
    sent.push({ url: String(url), init: init! });
    return new Response('{"result":"Open 9 to 5."}', { status: 200 });
  };

  const agent = createStageAgent(config, 'triage', controls);
  const reply = await agent.toolCtx.functionTools['lookup_info']!.execute({ question: 'hours' }, runOptions(agent));

  assert.equal(reply, '{"result":"Open 9 to 5."}');
  assert.equal(sent[0]!.url, 'http://api.test/api/v1/ai/tools/7/lookup_info');
  assert.equal((sent[0]!.init.headers as Record<string, string>)['X-Agent-Key'], 'k'.repeat(40));
  assert.deepEqual(JSON.parse(String(sent[0]!.init.body)), {
    name: 'lookup_info',
    args: { question: 'hours' },
    call: { call_id: 'room-1', from_number: '+15550001111' },
  });
});

test("the account's refusal (403) reaches the model as an answer, not an error", async () => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  globalThis.fetch = async () => new Response('{"result":"This service is temporarily unavailable."}', { status: 403 });

  const agent = createStageAgent(config, 'triage', controls);
  const reply = await agent.toolCtx.functionTools['lookup_info']!.execute({ question: 'x' }, runOptions(agent));
  assert.match(String(reply), /temporarily unavailable/);
});

test('a tool the API cannot answer becomes a ToolError the model can explain', async () => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  globalThis.fetch = async () => new Response('boom', { status: 500 });
  const quiet = console.error;
  console.error = () => {};
  try {
    const agent = createStageAgent(config, 'triage', controls);
    await assert.rejects(
      agent.toolCtx.functionTools['lookup_info']!.execute({ question: 'x' }, runOptions(agent)),
      (error: unknown) => error instanceof llm.ToolError && /take a message/.test(error.message),
    );
  } finally {
    console.error = quiet;
  }
});

test('end_call and transfer go through the call controls', async () => {
  const agent = createStageAgent(config, 'triage', controls);
  const before = ended;
  await agent.toolCtx.functionTools['end_call']!.execute({}, runOptions(agent));
  assert.equal(ended, before + 1);
  assert.equal(await agent.toolCtx.functionTools['transfer_to_human']!.execute({}, runOptions(agent)), 'transferred to +15550009999');
});

test('a refused end_call reaches the model as its answer, so the call carries on', async () => {
  const refusing: CallControls = { ...controls, endCall: () => 'The call stays open.' };
  const agent = createStageAgent(config, 'triage', refusing);
  const quiet = console.info;
  console.info = () => {};
  try {
    assert.equal(await agent.toolCtx.functionTools['end_call']!.execute({}, runOptions(agent)), 'The call stays open.');
  } finally {
    console.info = quiet;
  }
});

// ---- Hold lines: call 1552 (2026-12-07) went silent for twelve seconds after "make an appointment for
// the next time slot available": a hand-over, a 70 ms check_availability and the model call after it,
// with nothing said in between. The caller's "hello?" then cut off the answer as it was ready.

/** A tool's run context as the SDK hands it over, recording what the caller would hear and when. */
function toolRun(history: object[], events: string[], filler = async (_source: () => unknown, _timing: unknown,
  fn: () => Promise<unknown>) => fn()) {
  return {
    ctx: {
      session: {
        history: { items: history },
        say: (text: string, options: unknown) => {
          events.push(`say: ${text}`);
          assert.deepEqual(options, { addToChatCtx: false });
          return { id: 'speech' };
        },
      },
      // Whatever the model said before calling the tool has finished playing.
      waitForPlayout: async () => void events.push('played'),
      filler,
    },
    toolCallId: 'call-1',
    abortSignal: new AbortController().signal,
  } as never;
}

const caller = (textContent: string, createdAt = 1_000) => ({ type: 'message', role: 'user', textContent, createdAt });

async function runCheckAvailability(fresh: CallControls, history: object[], events: string[],
  filler?: Parameters<typeof toolRun>[2]) {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  globalThis.fetch = async () => {
    events.push('api');
    return new Response('{"slots":["09:00","09:30"]}', { status: 200 });
  };
  const agent = createStageAgent(config, 'scheduling', fresh);
  const quiet = console.info;
  console.info = () => {};
  try {
    const reply = await agent.toolCtx.functionTools['check_availability']!.execute({ date: 'today' }, toolRun(history, events, filler));
    events.push(`result: ${reply}`);
  } finally {
    console.info = quiet;
  }
}

test('a quick tool still says its hold line, before its result goes back, when the caller has heard nothing', async () => {
  const fresh = { ...controls, heldAtMs: 0 };
  const events: string[] = [];
  await runCheckAvailability(fresh, [caller('Just make an appointment for the next time slot available.')], events);

  // The request goes out first and is not held up by the line; the line is queued before the result
  // is handed back, so it plays ahead of the answer while the answer is worked out.
  assert.deepEqual(events, ['api', 'played', "say: Let me see what we've got.", 'result: {"slots":["09:00","09:30"]}']);
  assert.ok(fresh.heldAtMs > 0);
});

test('no hold line when the model spoke before the tool, or the caller already heard one since they spoke', async () => {
  const spoke: string[] = [];
  await runCheckAvailability({ ...controls, heldAtMs: 0 },
    [caller('Is Thursday free?'), { type: 'message', role: 'assistant', textContent: 'Let me check.' }], spoke);
  assert.ok(!spoke.some((e) => e.startsWith('say:')), spoke.join(' | '));

  const held: string[] = [];
  await runCheckAvailability({ ...controls, heldAtMs: 2_000 }, [caller('Is Thursday free?', 1_000)], held);
  assert.ok(!held.some((e) => e.startsWith('say:')), held.join(' | '));

  // A line said before the caller's latest words does not count: they have heard nothing since.
  const earlier: string[] = [];
  await runCheckAvailability({ ...controls, heldAtMs: 500 }, [caller('Is Thursday free?', 1_000)], earlier);
  assert.ok(earlier.includes("say: Let me see what we've got."), earlier.join(' | '));
});

test('a hand-over line does not hold back the tool\'s line: each covers its own model call', async () => {
  // Call 1552's timing: "Sure, one moment." covers the new stage's first model call; the tool's line then
  // covers the four seconds the model took to turn the free slots into words.
  const events: string[] = [];
  await runCheckAvailability({ ...controls, heldAtMs: 0, handedOverAtMs: 2_000 },
    [caller('Just make an appointment for the next time slot available.', 1_000)], events);
  assert.ok(events.includes("say: Let me see what we've got."), events.join(' | '));
});

test('a slow tool adds the later reassurance on the filler\'s timing', async () => {
  const events: string[] = [];
  let timing: unknown;
  await runCheckAvailability({ ...controls, heldAtMs: 0 }, [caller('Any time tomorrow?')], events,
    async (source, options, fn) => {
      timing = options;
      // Stands in for the SDK's scheduler: two quiet gaps go by while the tool runs.
      source();
      source();
      return fn();
    });
  assert.deepEqual(events.filter((e) => e.startsWith('say:')), [
    "say: Let me see what we've got.",
    "say: Thanks for bearing with me, it's just coming through.",
    'say: Sorry about the wait. Nearly there.',
  ]);
  assert.deepEqual(timing, { delay: 2_500, interval: 4_000, maxSteps: 2 });
});

test('a tool that fails while its hold line is said still reaches the model as a ToolError', async () => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  globalThis.fetch = async () => new Response('boom', { status: 500 });
  const unhandled: unknown[] = [];
  const onUnhandled = (reason: unknown) => void unhandled.push(reason);
  process.on('unhandledRejection', onUnhandled);
  const quiet = console.error;
  console.error = () => {};
  try {
    const run = toolRun([caller('Any time tomorrow?')], []) as { ctx: { waitForPlayout: () => Promise<void> } };
    // The answer fails while the line before the tool is still playing.
    run.ctx.waitForPlayout = () => new Promise((resolve) => setTimeout(resolve, 20));
    const agent = createStageAgent(config, 'scheduling', { ...controls, heldAtMs: 0 });
    await assert.rejects(
      agent.toolCtx.functionTools['check_availability']!.execute({ date: 'today' }, run as never),
      (error: unknown) => error instanceof llm.ToolError,
    );
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(unhandled, []);
  } finally {
    console.error = quiet;
    process.off('unhandledRejection', onUnhandled);
  }
});

test('a hand-over says a short line before the next stage answers, when the caller has heard nothing', () => {
  const events: string[] = [];
  const session = (items: object[]) => ({
    history: { items: items as never },
    say: (text: string, options: unknown) => {
      events.push(`say: ${text}`);
      assert.deepEqual(options, { addToChatCtx: false });
    },
    generateReply: () => void events.push('reply'),
  });

  const fresh = { ...controls, heldAtMs: 0, handedOverAtMs: 0 };
  enterStage(session([caller('Just make an appointment for the next time slot available.')]), fresh);
  // The line is queued first; the reply's model call starts at once and plays after it.
  assert.deepEqual(events, ['say: Sure, one moment.', 'reply']);
  assert.ok(fresh.handedOverAtMs > 0);
  assert.equal(fresh.heldAtMs, 0, 'the tool that may follow still says its own line');

  // A second hand-over in the same turn, or one after a tool's line, adds nothing: the caller just heard one.
  for (const said of [{ handedOverAtMs: 2_000 }, { heldAtMs: 2_000 }]) {
    events.length = 0;
    enterStage(session([caller('Book me in for nine.', 1_000)]), { ...controls, ...said });
    assert.deepEqual(events, ['reply'], JSON.stringify(said));
  }

  // The stage being left already said something: the next stage just answers.
  events.length = 0;
  enterStage(session([caller('Book me in.'), { type: 'message', role: 'assistant', textContent: "Sure, let's find a time." }]),
    { ...controls, heldAtMs: 0 });
  assert.deepEqual(events, ['reply']);

  // Hand-overs later in the call take the next line, so the caller does not hear the same one twice.
  events.length = 0;
  enterStage(session([{ type: 'agent_handoff' }, caller('And another one for my wife.')]), { ...controls, heldAtMs: 0 });
  assert.deepEqual(events, ['say: Okay, one second.', 'reply']);
});
