import assert from 'node:assert/strict';
import { afterEach, test } from 'node:test';
import { configForCall, fetchAgentConfigByNumber } from './frontly.ts';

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
