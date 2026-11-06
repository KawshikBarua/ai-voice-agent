// The Frontly API as the agent sees it: a tenant's whole call when one starts
// (GET /api/v1/voice/agent/{orgId}/config), its tool endpoints (POST /api/v1/ai/tools/{orgId}/{name}),
// and the report of each finished call (POST /api/v1/voice/agent/{orgId}/calls). All authenticated
// with X-Agent-Key.

import type { JSONSchema7 } from 'json-schema';

export type ToolKind = 'custom' | 'end_call' | 'transfer_call';

export interface ToolConfig {
  kind: ToolKind;
  name: string;
  description: string;
  /** JSON Schema for a custom tool's arguments. */
  parameters?: JSONSchema7 | null;
  /** How to fill the silence while a slow tool runs. Not used yet. */
  whileWaiting?: string | null;
  /** The E.164 number a transfer_call tool hands the caller to. */
  transferTo?: string | null;
}

export interface StageConfig {
  name: string;
  prompt: string;
  /** Only what this stage needs, on top of the general tools. */
  tools: ToolConfig[];
  /** The stages this one may hand over to, and when. */
  edges: { to: string; when: string }[];
}

export interface AgentConfig {
  organizationId: number;
  organizationName: string;
  timezone: string;
  /** The tenant's local date and time as the call starts, already worded for the model. */
  localTime: string;
  /** False when the account may not take calls (unpaid, suspended, stopped). */
  allowed: boolean;
  /** Said word for word as the call opens. */
  greeting: string;
  language: string;
  /** LiveKit Inference model ids, and the text-to-speech voice. */
  models: { stt: string; llm: string; tts: string; voice: string };
  generalPrompt: string;
  startStage: string;
  generalTools: ToolConfig[];
  stages: StageConfig[];
}

/** The call, as the tool endpoints need it. The numbers come from the phone network, never from
 * the model, and are absent on a web call. */
export interface CallInfo {
  orgId: number;
  callId: string;
  fromNumber?: string;
  toNumber?: string;
}

function setting(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`${name} is not set. Copy .env.example to .env.local and fill it in.`);
  return value;
}

const apiBase = () => setting('FRONTLY_API_BASE_URL').replace(/\/+$/, '');

/** The call config for an organization; null when it has no connected agent. */
export async function fetchAgentConfig(orgId: number): Promise<AgentConfig | null> {
  const response = await fetch(`${apiBase()}/api/v1/voice/agent/${orgId}/config`, {
    headers: { 'X-Agent-Key': setting('FRONTLY_AGENT_KEY') },
    signal: AbortSignal.timeout(10_000),
  });
  if (response.status === 404) return null;
  if (!response.ok)
    throw new Error(`The Frontly API refused the call config for organization ${orgId}: ` +
      `${response.status} ${await response.text()}`);
  return (await response.json()) as AgentConfig;
}

/** The call config for a phone call, found by the number the caller dialled; null when no
 * organization with a connected agent has that number. */
export async function fetchAgentConfigByNumber(dialed: string): Promise<AgentConfig | null> {
  const response = await fetch(`${apiBase()}/api/v1/voice/agent/by-number/config?to=${encodeURIComponent(dialed)}`, {
    headers: { 'X-Agent-Key': setting('FRONTLY_AGENT_KEY') },
    signal: AbortSignal.timeout(10_000),
  });
  if (response.status === 404) return null;
  if (!response.ok)
    throw new Error(`The Frontly API refused the call config for ${dialed}: ${response.status} ${await response.text()}`);
  return (await response.json()) as AgentConfig;
}

/**
 * The tenant this call is for, and its config. Null when nobody answers it.
 *
 * On a phone call the number dialled is the only thing that says whose call it is, so a call without
 * one is answered by nobody. It must never fall through to DEFAULT_ORG_ID, which would put one tenant's
 * agent on another tenant's caller. A browser test call names its tenant in the room's dispatch metadata
 * ({"orgId": n}), and DEFAULT_ORG_ID is for a room opened by hand while developing.
 */
export async function configForCall(call: {
  metadata?: string;
  dialed?: string;
  isPhoneCall: boolean;
}): Promise<AgentConfig | null> {
  if (call.dialed) return fetchAgentConfigByNumber(call.dialed);
  if (call.isPhoneCall) return null;

  let orgId = 0;
  try {
    orgId = Number(JSON.parse(call.metadata || '{}').orgId) || 0;
  } catch {
    // Not JSON: not a test call.
  }
  if (Number.isInteger(orgId) && orgId > 0) return fetchAgentConfig(orgId);

  const fallback = Number(process.env.DEFAULT_ORG_ID);
  return Number.isInteger(fallback) && fallback > 0 ? fetchAgentConfig(fallback) : null;
}

/**
 * Runs a custom tool on the Frontly API and returns its reply for the model to read. A 403 is the
 * account's refusal, worded for the model to act on, so it is returned like any other answer;
 * anything else that is not a success throws.
 */
export async function callTool(call: CallInfo, name: string, args: unknown): Promise<string> {
  const response = await fetch(`${apiBase()}/api/v1/ai/tools/${call.orgId}/${encodeURIComponent(name)}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Agent-Key': setting('FRONTLY_AGENT_KEY') },
    body: JSON.stringify({
      name,
      args: args ?? {},
      call: { call_id: call.callId, from_number: call.fromNumber, to_number: call.toNumber },
    }),
    signal: AbortSignal.timeout(20_000),
  });

  const body = await response.text();
  if (response.ok || response.status === 403) return body;
  throw new Error(`Tool ${name} failed for organization ${call.orgId}: ${response.status} ${body}`);
}

/** What the agent knows about a call once it has ended. Times are Unix milliseconds. */
export interface CallReport {
  callId: string;
  fromNumber?: string;
  webCall: boolean;
  startedAtMs: number;
  endedAtMs: number;
  transferred: boolean;
  transcript?: string;
  summary?: string;
  recordingUrl?: string;
}

/**
 * Hands a finished call to the Frontly API, a few times if it has to: this is what the call's history
 * and minutes are built from. LiveKit's webhook records the phone calls this does not get through for,
 * without the transcript.
 */
export async function reportCall(orgId: number, report: CallReport): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    try {
      const response = await fetch(`${apiBase()}/api/v1/voice/agent/${orgId}/calls`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Agent-Key': setting('FRONTLY_AGENT_KEY') },
        body: JSON.stringify(report),
        signal: AbortSignal.timeout(10_000),
      });
      if (response.ok) return;
      throw new Error(`${response.status} ${await response.text()}`);
    } catch (error) {
      if (attempt === 3) throw error;
      await new Promise((resolve) => setTimeout(resolve, attempt * 2_000));
    }
  }
}
