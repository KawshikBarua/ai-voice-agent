// How the agent drives the models the API names for a call: the voice id the text-to-speech model
// needs, the options that keep the language model quick, and how the voice is allowed to emote.

import type { voice } from '@livekit/agents';
import type { AgentConfig } from './frontly.ts';

/**
 * Cartesia voices for the four voices a tenant can choose, by the name the API sends for Deepgram.
 *
 * The API sends a Cartesia voice id itself once it is configured for Cartesia (Shared/AgentVoices.cs
 * holds the same table); this is the net under an API that still sends a Deepgram name, so a voice
 * name is never handed to a model that cannot read it. All four are voices Cartesia recommends for
 * voice agents: Katie, Jacqueline, Brooke and Jameson.
 */
export const CARTESIA_VOICES: Readonly<Record<string, string>> = {
  athena: 'f786b574-daa5-4673-aa0c-cbe3e8534c02',
  thalia: '9626c31c-bec5-4cca-baa8-f8ba9e84c8bc',
  andromeda: 'e07c00bc-4134-4eae-9ea4-1a55fb45746b',
  odysseus: 'a5136bf9-224c-4d76-b823-52bd5efcffcc',
};

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The voice id to hand the text-to-speech model the call is configured with. */
export function ttsVoiceFor(models: Pick<AgentConfig['models'], 'tts' | 'voice'>): string {
  if (!models.tts.startsWith('cartesia/') || UUID.test(models.voice)) return models.voice;
  return CARTESIA_VOICES[models.voice.trim().toLowerCase()] ?? CARTESIA_VOICES.athena!;
}

/**
 * Request options for the language model.
 *
 * Gemini 3 models think before they answer, and on a phone line every second of that thinking is
 * a second of silence after the caller stops talking. A receptionist's turns are short and its hard
 * facts come from tools, so it thinks at the lowest level LiveKit Inference accepts for them.
 */
export function llmOptionsFor(model: string): Record<string, unknown> {
  return /^google\/gemini-3/.test(model) ? { reasoning_effort: 'low' } : {};
}

/**
 * How the agent's voice is steered: the language model marks each sentence with how it should be
 * said, and the text-to-speech model renders it. Only text-to-speech models with a markup dialect
 * (Cartesia, Inworld, xAI, Fish Audio) can do this; with any other the setting stays off by itself.
 */
export const EXPRESSIVE: voice.ExpressiveOptions = {
  // No "um"s and no laughs or sighs: this is a business answering its phone.
  speechSteering: { disfluencies: false, nonverbalSounds: false },
  ttsInstructionsAppend: [
    'You are the receptionist on the phone for a trades or service business. The delivery markers are the',
    'one exception to never writing stage directions: they are not spoken, they set how each sentence sounds.',
    'Pick the feeling each sentence actually carries:',
    '- warm and content when you greet someone or say goodbye;',
    '- sympathetic when they describe a problem, and calm and reassuring, never excited, for anything',
    '  urgent or unsafe, such as a leak, no heat, no power or a smell of gas, or when they are upset;',
    '- pleased when a time is free or a booking is done;',
    '- apologetic when a time is taken or you cannot help;',
    '- slow and clear for prices, times, dates, addresses and reference numbers.',
    'Keep it natural: most sentences are neutral or content, and the feeling changes only when the moment does.',
  ].join('\n'),
};
