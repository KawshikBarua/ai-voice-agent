import assert from 'node:assert/strict';
import { test } from 'node:test';
import { CARTESIA_VOICES, llmOptionsFor, ttsVoiceFor } from './models.ts';

test('a Cartesia call gets a Cartesia voice id, whatever the API sent', () => {
  assert.equal(ttsVoiceFor({ tts: 'cartesia/sonic-3', voice: 'athena' }), CARTESIA_VOICES.athena);
  assert.equal(ttsVoiceFor({ tts: 'cartesia/sonic-3', voice: 'Odysseus' }), CARTESIA_VOICES.odysseus);
  assert.equal(ttsVoiceFor({ tts: 'cartesia/sonic-3', voice: 'nobody' }), CARTESIA_VOICES.athena);
  const id = '9626c31c-bec5-4cca-baa8-f8ba9e84c8bc';
  assert.equal(ttsVoiceFor({ tts: 'cartesia/sonic-3', voice: id }), id);
});

test('other voice models keep the voice the API sent', () => {
  assert.equal(ttsVoiceFor({ tts: 'deepgram/aura-2', voice: 'athena' }), 'athena');
});

test('Gemini 3 models think at the low setting; others are left alone', () => {
  assert.deepEqual(llmOptionsFor('google/gemini-3-flash'), { reasoning_effort: 'low' });
  assert.deepEqual(llmOptionsFor('google/gemini-3.5-flash'), { reasoning_effort: 'low' });
  assert.deepEqual(llmOptionsFor('openai/gpt-4.1-mini'), {});
  assert.deepEqual(llmOptionsFor('google/gemini-2.5-flash'), {});
});
