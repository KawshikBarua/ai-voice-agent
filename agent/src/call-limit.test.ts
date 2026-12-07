import { llm } from '@livekit/agents';
import assert from 'node:assert/strict';
import { afterEach, beforeEach, mock, test } from 'node:test';
import { hangUpAtTimeLimit } from './call-limit.ts';
import { TIME_LIMIT_FAREWELL, WRAP_UP_NOTE } from './conversation.ts';

const TEN_MINUTES = 600_000;

beforeEach(() => mock.timers.enable({ apis: ['setTimeout', 'Date'], now: 1_000_000 }));
afterEach(() => mock.timers.reset());

/** A call as far as the limit can see it: what was added to the conversation, how it was ended. */
function fakeCall() {
  const conversation = llm.ChatContext.empty();
  const endings: { force?: boolean; farewell?: string }[] = [];
  const shutdown: (() => Promise<void>)[] = [];
  return {
    conversation,
    endings,
    shutdown,
    job: { addShutdownCallback: (callback: () => Promise<void>) => void shutdown.push(callback) },
    session: {
      currentAgent: {
        chatCtx: conversation,
        updateChatCtx: async (updated: llm.ChatContext) => {
          conversation.items = updated.items;
        },
      },
    },
    controls: {
      call: { orgId: 7, callId: 'room-1' },
      endCall: (options?: { force?: boolean; farewell?: string }) => {
        endings.push(options ?? {});
        return undefined;
      },
    },
  };
}

const notes = (conversation: llm.ChatContext) =>
  conversation.items.filter((item) => item.type === 'message' && item.role === 'system')
    .map((item) => (item as llm.ChatMessage).textContent);

/** Lets the wrap-up's own awaits finish after its timer fires. */
const settle = () => new Promise((resolve) => setImmediate(resolve));

test('a minute before the limit the model is told to wrap up, and nothing ends yet', async () => {
  const call = fakeCall();
  hangUpAtTimeLimit(call.job, call.session, call.controls, Date.now(), TEN_MINUTES);

  mock.timers.tick(TEN_MINUTES - 60_001);
  await settle();
  assert.deepEqual(notes(call.conversation), []);

  mock.timers.tick(1);
  await settle();
  assert.deepEqual(notes(call.conversation), [WRAP_UP_NOTE]);
  assert.deepEqual(call.endings, []);
});

test('at the limit the call is ended, whatever the caller last said, with the time-limit goodbye', async () => {
  const call = fakeCall();
  hangUpAtTimeLimit(call.job, call.session, call.controls, Date.now(), TEN_MINUTES);

  mock.timers.tick(TEN_MINUTES - 1);
  await settle();
  assert.deepEqual(call.endings, []);

  mock.timers.tick(1);
  assert.deepEqual(call.endings, [{ force: true, farewell: TIME_LIMIT_FAREWELL }]);
});

test('the limit counts from when the caller joined, not from when the agent got going', async () => {
  const call = fakeCall();
  // The caller joined nine and a half minutes before the session was ready.
  hangUpAtTimeLimit(call.job, call.session, call.controls, Date.now() - 570_000, TEN_MINUTES);

  mock.timers.tick(0);
  await settle();
  assert.deepEqual(notes(call.conversation), [WRAP_UP_NOTE], 'the wrap-up is already due');

  mock.timers.tick(29_999);
  assert.deepEqual(call.endings, []);
  mock.timers.tick(1);
  assert.equal(call.endings.length, 1);
});

test('a call that ends before the limit is left alone once it is over', async () => {
  const call = fakeCall();
  hangUpAtTimeLimit(call.job, call.session, call.controls, Date.now(), TEN_MINUTES);

  mock.timers.tick(120_000);
  for (const callback of call.shutdown) await callback();
  mock.timers.tick(TEN_MINUTES);
  await settle();

  assert.deepEqual(notes(call.conversation), []);
  assert.deepEqual(call.endings, []);
});

test('if the model cannot be told, the call is still ended at the limit', async () => {
  const call = fakeCall();
  call.session.currentAgent.updateChatCtx = async () => {
    throw new Error('the session is closing');
  };
  const warn = mock.method(console, 'warn', () => {});
  hangUpAtTimeLimit(call.job, call.session, call.controls, Date.now(), TEN_MINUTES);

  mock.timers.tick(TEN_MINUTES - 60_000);
  await settle();
  assert.equal(warn.mock.callCount(), 1);

  mock.timers.tick(60_000);
  assert.equal(call.endings.length, 1);
  warn.mock.restore();
});

test('the limit is ten minutes when nothing else is set', async () => {
  const call = fakeCall();
  delete process.env.MAX_CALL_MINUTES;
  hangUpAtTimeLimit(call.job, call.session, call.controls, Date.now());

  mock.timers.tick(TEN_MINUTES - 1);
  assert.deepEqual(call.endings, []);
  mock.timers.tick(1);
  assert.equal(call.endings.length, 1);
});
