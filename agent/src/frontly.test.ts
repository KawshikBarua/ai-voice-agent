import assert from 'node:assert/strict';
import { afterEach, test } from 'node:test';
import { fetchAgentConfigByNumber } from './frontly.ts';

const realFetch = globalThis.fetch;
afterEach(() => {
  globalThis.fetch = realFetch;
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
