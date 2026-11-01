// What the agent makes of a finished call: the transcript, a short summary, and the recording.

import { inference, llm } from '@livekit/agents';
import { PutObjectCommand, S3Client } from '@aws-sdk/client-s3';
import { randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import type { CallInfo } from './frontly.ts';

/** What was said, one line per turn, the way the Calls screen shows it. */
export function transcriptOf(items: readonly llm.ChatItem[]): string {
  return items
    .flatMap((item) => {
      if (item.type !== 'message' || (item.role !== 'user' && item.role !== 'assistant')) return [];
      const text = item.textContent?.trim();
      return text ? [`${item.role === 'user' ? 'User' : 'Agent'}: ${text}`] : [];
    })
    .join('\n');
}

const SUMMARY_INSTRUCTIONS =
  'Summarise this phone call to a business in one or two plain sentences, for the staff who will read ' +
  'it: who called, what they wanted, and how it ended, including anything booked, cancelled or left for ' +
  'someone to follow up. Say only what the transcript shows.';

/** A short summary for the Calls screen, or undefined when the caller never said anything. */
export async function summarizeCall(transcript: string, model: ConstructorParameters<typeof inference.LLM>[0]['model']): Promise<string | undefined> {
  if (!transcript.split('\n').some((line) => line.startsWith('User:'))) return undefined;

  const chatCtx = llm.ChatContext.empty();
  chatCtx.addMessage({ role: 'system', content: SUMMARY_INSTRUCTIONS });
  chatCtx.addMessage({ role: 'user', content: transcript });

  const stream = new inference.LLM({ model }).chat({ chatCtx });
  let summary = '';
  for await (const chunk of stream) summary += chunk.delta?.content ?? '';
  return summary.trim() || undefined;
}

/**
 * Puts the session's recording in S3-compatible storage (Cloudflare R2, say) and returns where it can
 * be played from. Undefined when no storage is configured. The object's name cannot be guessed, since
 * the Calls screen plays it straight from that address.
 */
export async function uploadRecording(sessionDirectory: string, call: CallInfo): Promise<string | undefined> {
  const bucket = process.env.RECORDING_S3_BUCKET;
  const publicUrl = process.env.RECORDING_PUBLIC_URL;
  if (!bucket || !publicUrl) return undefined;

  const key = `recordings/org-${call.orgId}/${randomUUID()}.ogg`;
  const s3 = new S3Client({
    region: process.env.RECORDING_S3_REGION || 'auto',
    endpoint: process.env.RECORDING_S3_ENDPOINT || undefined,
    credentials: {
      accessKeyId: process.env.RECORDING_S3_ACCESS_KEY ?? '',
      secretAccessKey: process.env.RECORDING_S3_SECRET_KEY ?? '',
    },
  });
  await s3.send(new PutObjectCommand({
    Bucket: bucket,
    Key: key,
    Body: await readFile(path.join(sessionDirectory, 'audio.ogg')),
    ContentType: 'audio/ogg',
  }));
  return `${publicUrl.replace(/\/+$/, '')}/${key}`;
}
