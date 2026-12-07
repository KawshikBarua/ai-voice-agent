import assert from 'node:assert/strict';
import { afterEach, test } from 'node:test';
import {
  OUTAGE_MESSAGE, configForCall, fetchAgentConfigByNumber, openingLine, reportCall, reportCallProgress,
} from './frontly.ts';

const realFetch = globalThis.fetch;
afterEach(() => {
  globalThis.fetch = realFetch;
  delete process.env.DEFAULT_ORG_ID;
});

const useApi = (respond: (url: string) => Response) => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  const urls: string[] = [];
  globalThis.fetch = async (url) => {
    urls.push(String(url));
    return respond(String(url));
  };
  return urls;
};

test('a phone call finds its tenant by the dialled number, with the + encoded', async () => {
  const urls = useApi(() => new Response(JSON.stringify({ organizationId: 1 }), { status: 200 }));
  const config = await fetchAgentConfigByNumber('+12176991707');
  assert.equal(config?.organizationId, 1);
  // A bare + in a query string reads as a space, which would match nobody's number.
  assert.equal(urls[0], 'http://api.test/api/v1/voice/agent/by-number/config?to=%2B12176991707');
});

test('a number nobody has is no tenant rather than an error', async () => {
  useApi(() => new Response('{"error":"No organization answers +15550000000."}', { status: 404 }));
  assert.equal(await fetchAgentConfigByNumber('+15550000000'), null);
});

test('any other refusal is an error, not a silently unanswered call', async () => {
  useApi(() => new Response('{"error":"Invalid agent key."}', { status: 401 }));
  await assert.rejects(fetchAgentConfigByNumber('+12176991707'), /401/);
});

const ok = () => new Response(JSON.stringify({ organizationId: 7 }), { status: 200 });

test('a phone call with no dialled number is answered by nobody, whatever the default organization', async () => {
  const urls = useApi(ok);
  process.env.DEFAULT_ORG_ID = '1';
  assert.equal(await configForCall({ isPhoneCall: true }), null);
  assert.deepEqual(urls, []);
});

test('a phone call goes by the number dialled, not the default organization', async () => {
  const urls = useApi(ok);
  process.env.DEFAULT_ORG_ID = '1';
  await configForCall({ dialed: '+12178667714', isPhoneCall: true });
  assert.equal(urls[0], 'http://api.test/api/v1/voice/agent/by-number/config?to=%2B12178667714');
});

test('a phone call to a number nobody has does not reach the default organization', async () => {
  const urls = useApi(() => new Response('{}', { status: 404 }));
  process.env.DEFAULT_ORG_ID = '1';
  assert.equal(await configForCall({ dialed: '+15550000000', isPhoneCall: true }), null);
  assert.equal(urls.length, 1);
});

test('a browser test call takes its tenant from the dispatch metadata', async () => {
  const urls = useApi(ok);
  process.env.DEFAULT_ORG_ID = '1';
  await configForCall({ metadata: '{"orgId":15}', isPhoneCall: false });
  assert.equal(urls[0], 'http://api.test/api/v1/voice/agent/15/config');
});

test('only a room opened by hand falls back to the default organization', async () => {
  const urls = useApi(ok);
  process.env.DEFAULT_ORG_ID = '1';
  await configForCall({ isPhoneCall: false });
  assert.equal(urls[0], 'http://api.test/api/v1/voice/agent/1/config');
});

test('with no default organization, a room opened by hand is answered by nobody', async () => {
  const urls = useApi(ok);
  assert.equal(await configForCall({ metadata: 'not json', isPhoneCall: false }), null);
  assert.deepEqual(urls, []);
});

// ---- When the API cannot be reached: the caller must hear an outage, never "not in service" ----

test('a tunnel whose far end is offline is an outage, not a number nobody has', async () => {
  const urls = useApi(() => new Response('<html>ERR_NGROK_3200 endpoint is offline</html>', {
    status: 404,
    headers: { 'ngrok-error-code': 'ERR_NGROK_3200', 'Content-Type': 'text/html' },
  }));
  await assert.rejects(fetchAgentConfigByNumber('+12176991707'), /404 ERR_NGROK_3200/);
  assert.equal(urls.length, 2, 'a quick failure is tried once more');
});

test('a 404 that is not the API\'s own JSON is an outage too', async () => {
  useApi(() => new Response('Not Found', { status: 404 }));
  await assert.rejects(fetchAgentConfigByNumber('+12176991707'));
});

test('the API\'s own "nobody has this number" is asked only once', async () => {
  const urls = useApi(() => new Response('{"error":"No organization answers +15550000000."}', { status: 404 }));
  assert.equal(await fetchAgentConfigByNumber('+15550000000'), null);
  assert.equal(urls.length, 1);
});

test('a dropped connection is retried once, and the call goes ahead', async () => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  let calls = 0;
  globalThis.fetch = async () => {
    calls++;
    if (calls === 1) throw new TypeError('fetch failed');
    return new Response(JSON.stringify({ organizationId: 3 }), { status: 200 });
  };
  const config = await fetchAgentConfigByNumber('+12176991707');
  assert.equal(config?.organizationId, 3);
  assert.equal(calls, 2);
});

test('a server error is retried once, then reported as an outage', async () => {
  const urls = useApi(() => new Response('boom', { status: 502 }));
  await assert.rejects(fetchAgentConfigByNumber('+12176991707'), /502/);
  assert.equal(urls.length, 2);
});

test('a refused agent key is not retried', async () => {
  const urls = useApi(() => new Response('{"error":"Invalid agent key."}', { status: 401 }));
  await assert.rejects(fetchAgentConfigByNumber('+12176991707'), /401/);
  assert.equal(urls.length, 1);
});

// ---- The agent always speaks first ----

test('the greeting is said exactly as the tenant wrote it, trimmed', () => {
  assert.equal(openingLine({ greeting: '  Harbour Plumbing, this is Ava.  ', organizationName: 'Harbour Plumbing' }),
    'Harbour Plumbing, this is Ava.');
});

test('a blank greeting still opens the call, with the business name', () => {
  assert.equal(openingLine({ greeting: '   ', organizationName: 'Harbour Plumbing' }),
    'Thanks for calling Harbour Plumbing. How can I help?');
  assert.equal(openingLine({ greeting: '', organizationName: '' }), 'Thanks for calling. How can I help?');
});

test('the outage message asks the caller to call back', () => {
  assert.match(OUTAGE_MESSAGE, /try again/);
});

// ---- Reporting calls: while they run, and once they end ----

const posted = (respond: () => Response) => {
  process.env.FRONTLY_API_BASE_URL = 'http://api.test';
  process.env.FRONTLY_AGENT_KEY = 'k'.repeat(40);
  const bodies: Record<string, unknown>[] = [];
  globalThis.fetch = async (_url, init) => {
    bodies.push(JSON.parse(String(init?.body)));
    return respond();
  };
  return bodies;
};

const live = { callId: 'room-1', fromNumber: '+15550100151', webCall: false, startedAtMs: 1_000, endedAtMs: 31_000 };

test('a live call is reported as in progress, to the same endpoint as its end', async () => {
  const bodies = posted(() => new Response('{}', { status: 200 }));
  await reportCallProgress(7, live);
  assert.deepEqual(bodies, [{ ...live, transferred: false, inProgress: true }]);
});

test('a live report that fails is not retried: the next one is half a minute away', async () => {
  const bodies = posted(() => new Response('boom', { status: 502 }));
  await assert.rejects(reportCallProgress(7, live), /502/);
  assert.equal(bodies.length, 1);
});

test('the report of a finished call says nothing about being in progress', async () => {
  const bodies = posted(() => new Response('{}', { status: 200 }));
  await reportCall(7, { ...live, transferred: true, transcript: 'Caller: hi' });
  assert.equal(bodies.length, 1);
  assert.equal(bodies[0]!.inProgress, undefined);
  assert.equal(bodies[0]!.transferred, true);
});
