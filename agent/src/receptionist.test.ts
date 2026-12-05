import { llm } from '@livekit/agents';
import assert from 'node:assert/strict';
import { afterEach, test } from 'node:test';
import type { AgentConfig, ToolConfig } from './frontly.ts';
import { type CallControls, createStageAgent } from './receptionist.ts';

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
  call: { orgId: 7, callId: 'room-1', fromNumber: '+15550001111' },
  endCall: () => void ended++,
  transfer: async (to) => `transferred to ${to}`,
};

// The run context a tool receives; the agent's tools only read the session's current agent.
const runOptions = (agent: unknown) =>
  ({ ctx: { session: { currentAgent: agent } }, toolCallId: 'call-1', abortSignal: new AbortController().signal }) as never;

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

test('a slow tool plays a hold line, unless the model already said something itself', async () => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  globalThis.fetch = async () => new Response('{"result":"ok"}', { status: 200 });

  const run = async (history: { type: string; role: string; textContent: string }[]) => {
    const said: string[] = [];
    let timing: unknown;
    const ctx = {
      session: {
        history: { items: history },
        say: (text: string, options: unknown) => {
          said.push(text);
          assert.deepEqual(options, { addToChatCtx: false });
          return { id: 'speech' };
        },
      },
      // Stands in for the SDK's scheduler: two idle gaps go by while the tool runs.
      filler: async (source: () => unknown, options: unknown, fn: () => Promise<unknown>) => {
        timing = options;
        source();
        source();
        return fn();
      },
    };
    const agent = createStageAgent(config, 'triage', controls);
    const quiet = console.info;
    console.info = () => {};
    try {
      const reply = await agent.toolCtx.functionTools['lookup_info']!.execute(
        { question: 'hours' },
        { ctx, toolCallId: 'call-1', abortSignal: new AbortController().signal } as never,
      );
      assert.equal(reply, '{"result":"ok"}');
    } finally {
      console.info = quiet;
    }
    return { said, timing };
  };

  const fresh = await run([{ type: 'message', role: 'user', textContent: 'What time do you close?' }]);
  assert.deepEqual(fresh.said, ['One moment, let me check that for you.', "Thanks for bearing with me, it's just coming through."]);
  assert.deepEqual(fresh.timing, { delay: 350, interval: 4_000, maxSteps: 3 });

  const acknowledged = await run([
    { type: 'message', role: 'user', textContent: 'What time do you close?' },
    { type: 'message', role: 'assistant', textContent: 'Let me have a look.' },
  ]);
  assert.deepEqual(acknowledged.said, ["Thanks for bearing with me, it's just coming through."]);
});
