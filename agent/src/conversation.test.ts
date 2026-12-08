import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  TIME_LIMIT_FAREWELL, agentSpokeSinceCaller, callerHeardSince, callerSoundsFinished, holdLines, maxCallMs, saidGoodbye,
} from './conversation.ts';

test('a goodbye is recognised in what the agent said', () => {
  for (const text of ['Thanks for calling, goodbye!', 'Okay, bye for now.', 'Have a great rest of your day.', 'Take care.'])
    assert.ok(saidGoodbye(text), text);
  for (const text of ['Is there anything else I can help with?', 'Thursday at two works.', ''])
    assert.ok(!saidGoodbye(text), text);
});

test('the caller is finished when they say so, thank and stop, or turn down "anything else"', () => {
  assert.ok(callerSoundsFinished("No, that's all, thanks.", ''));
  assert.ok(callerSoundsFinished('Okay thank you so much', ''));
  assert.ok(callerSoundsFinished('Alright, bye.', ''));
  assert.ok(callerSoundsFinished("I'm good, cheers", ''));
  assert.ok(callerSoundsFinished('No.', 'Is there anything else I can help you with?'));
  assert.ok(callerSoundsFinished('Nope', 'Anything else today?'));
});

test('the caller is not finished while they are still asking for something', () => {
  assert.ok(!callerSoundsFinished('My water heater is leaking, can someone come today?', ''));
  assert.ok(!callerSoundsFinished('No, the other address', 'Is that 12 Main Street?'));
  assert.ok(!callerSoundsFinished('Thanks, and could you also check whether you do boiler servicing on weekends?', ''));
  assert.ok(!callerSoundsFinished('', 'Anything else?'));
});

test("hold lines use the tool's own example phrase, else one that fits its name", () => {
  assert.equal(holdLines({ name: 'lookup_info', whileWaiting: "Say something short and natural like 'let me have a look' — one short phrase only." })[0],
    'Let me have a look.');
  assert.equal(holdLines({ name: 'book_appointment', whileWaiting: "Say something short like 'right, let me get that booked in' — one short phrase only." })[0],
    'Right, let me get that booked in.');
  assert.equal(holdLines({ name: 'check_service_area' })[0], 'Let me just check we cover that area.');
  assert.equal(holdLines({ name: 'check_availability' })[0], "Let me see what we've got.");
  assert.equal(holdLines({ name: 'cancel_appointment' })[0], 'Bear with me while I sort that out.');
  assert.equal(holdLines({ name: 'check_appointment' })[0], 'Let me pull that up.');
  assert.equal(holdLines({ name: 'lookup_info', whileWaiting: null })[0], 'One moment, let me check that for you.');
  assert.equal(holdLines({ name: 'x' }).length, 3);
});

test('whether the agent already spoke since the caller', () => {
  const user = { type: 'message', role: 'user', textContent: 'Is Thursday free?' };
  const agent = { type: 'message', role: 'assistant', textContent: 'Let me check.' };
  const call = { type: 'function_call' };
  assert.ok(!agentSpokeSinceCaller([user]));
  assert.ok(agentSpokeSinceCaller([user, agent, call]));
  assert.ok(!agentSpokeSinceCaller([agent, user, call]));
  assert.ok(!agentSpokeSinceCaller([]));
});

test('whether the caller has heard anything since they spoke: the agent, or a hold line after them', () => {
  const user = { type: 'message', role: 'user', textContent: 'Next free slot, please.', createdAt: 5_000 };
  const agent = { type: 'message', role: 'assistant', textContent: 'Let me check.', createdAt: 6_000 };
  const call = { type: 'function_call', createdAt: 6_500 };
  assert.ok(!callerHeardSince([user, call], 0));
  assert.ok(!callerHeardSince([user, call], 4_000), 'a hold line before their words does not count');
  assert.ok(callerHeardSince([user, call], 7_000));
  assert.ok(callerHeardSince([user, agent, call], 0));
  assert.ok(!callerHeardSince([agent, user], 0));
  assert.ok(!callerHeardSince([], 0));
});

test('calls are limited to ten minutes unless MAX_CALL_MINUTES gives another positive number', () => {
  assert.equal(maxCallMs(undefined), 600_000);
  assert.equal(maxCallMs(''), 600_000);
  assert.equal(maxCallMs('  '), 600_000);
  assert.equal(maxCallMs('15'), 900_000);
  assert.equal(maxCallMs(' 2.5 '), 150_000);
  for (const bad of ['0', '-5', 'ten', 'Infinity']) assert.equal(maxCallMs(bad), 600_000, bad);
});

test('the time-limit farewell counts as a goodbye, so it is never followed by a second one', () => {
  assert.ok(saidGoodbye(TIME_LIMIT_FAREWELL));
});
