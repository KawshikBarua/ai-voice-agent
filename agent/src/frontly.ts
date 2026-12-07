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

/** How long the caller can be kept waiting on one attempt at their call's config. */
const CONFIG_TIMEOUT_MS = 7_000;

/** A failure this quick is a dropped connection or a tunnel reconnecting, worth one more try; a slow
 * one has already kept the caller waiting long enough. */
const QUICK_FAILURE_MS = 3_000;

/**
 * Whether a 404 is the API's own "nobody has this" rather than something in front of it.
 *
 * The API answers a number or organization it does not know with a JSON body. A tunnel whose far end
 * is offline answers 404 too — ngrok's ERR_NGROK_3200 is an HTML page — and reading that as "no such
 * number" told real callers the business was not in service whenever the API's PC was asleep.
 */
async function isApiNotFound(response: Response): Promise<boolean> {
  if (response.status !== 404 || response.headers.get('ngrok-error-code')) return false;
  try {
    const body: unknown = JSON.parse(await response.text());
    return typeof body === 'object' && body !== null && !Array.isArray(body);
  } catch {
    return false;
  }
}

/**
 * One call's config from the API: null when the API says nobody answers it, and an error when the API
 * could not be reached or refused — which the agent says out loud as an outage, never as "not in
 * service". A quick failure is tried once more before giving up.
 */
async function getConfig(url: string, what: string): Promise<AgentConfig | null> {
  for (let attempt = 1; ; attempt++) {
    const started = Date.now();
    try {
      const response = await fetch(url, {
        headers: { 'X-Agent-Key': setting('FRONTLY_AGENT_KEY') },
        signal: AbortSignal.timeout(CONFIG_TIMEOUT_MS),
      });
      if (response.ok) return (await response.json()) as AgentConfig;
      if (await isApiNotFound(response)) return null;
      // 4xx other than an API 404 is a refusal (a wrong agent key, a bad number): no retry helps it.
      const retryable = response.status === 404 || response.status >= 500;
      const error = new Error(`The Frontly API refused the call config for ${what}: ` +
        `${response.status} ${response.headers.get('ngrok-error-code') ?? ''}`.trimEnd());
      if (!retryable) throw Object.assign(error, { final: true });
      throw error;
    } catch (error) {
      if ((error as { final?: boolean }).final || attempt === 2 || Date.now() - started > QUICK_FAILURE_MS) throw error;
      await new Promise((resolve) => setTimeout(resolve, 400));
    }
  }
}

/** The call config for an organization; null when it has no connected agent. */
export function fetchAgentConfig(orgId: number): Promise<AgentConfig | null> {
  return getConfig(`${apiBase()}/api/v1/voice/agent/${orgId}/config`, `organization ${orgId}`);
}

/** The call config for a phone call, found by the number the caller dialled; null when no
 * organization with a connected agent has that number. */
export function fetchAgentConfigByNumber(dialed: string): Promise<AgentConfig | null> {
  return getConfig(`${apiBase()}/api/v1/voice/agent/by-number/config?to=${encodeURIComponent(dialed)}`, dialed);
}

/**
 * The first thing the caller hears. The tenant's greeting word for word; if it ever arrives blank,
 * a plain one with the business's name rather than silence, so the agent always speaks first.
 */
export function openingLine(config: Pick<AgentConfig, 'greeting' | 'organizationName'>): string {
  const greeting = config.greeting?.trim();
  if (greeting) return greeting;
  const business = config.organizationName?.trim();
  return business ? `Thanks for calling ${business}. How can I help?` : 'Thanks for calling. How can I help?';
}

/** Said when the call's config cannot be fetched at all: the caller still hears a person-like
 * answer and a reason to call back, instead of ringing or dead air. */
export const OUTAGE_MESSAGE =
  "Thanks for calling. Sorry, we can't take your call right now. Please try again in a few minutes. Goodbye.";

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

/** What the agent knows about a call, while it runs or once it has ended. Times are Unix milliseconds;
 * while the call runs, `endedAtMs` is the moment of the report. */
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
  /** The call is still going. Puts it on record from its first moment and keeps its length current,
   * so its minutes count while it runs and are billed even if no report of its end ever arrives. */
  inProgress?: boolean;
}

/** How often a live call's length is sent to the API. The API closes a call it has heard nothing about
 * for two minutes at the length last sent, so this must stay well under that. */
export const PROGRESS_INTERVAL_MS = 30_000;

/**
 * Hands a call to the Frontly API, retrying up to `attempts` times: this is what the call's history
 * and minutes are built from. LiveKit's webhook records the phone calls the final report does not get
 * through for, without the transcript.
 */
export async function reportCall(orgId: number, report: CallReport, attempts = 3): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    try {
      const response = await fetch(`${apiBase()}/api/v1/voice/agent/${orgId}/calls`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Agent-Key': setting('FRONTLY_AGENT_KEY') },
        body: JSON.stringify(report),
        signal: AbortSignal.timeout(report.inProgress ? 5_000 : 10_000),
      });
      if (response.ok) return;
      throw new Error(`${response.status} ${await response.text()}`);
    } catch (error) {
      if (attempt >= attempts) throw error;
      await new Promise((resolve) => setTimeout(resolve, attempt * 2_000));
    }
  }
}

/** One report of a call that is still going. Tried once: the next one is only half a minute away. */
export function reportCallProgress(orgId: number,
  report: Pick<CallReport, 'callId' | 'fromNumber' | 'webCall' | 'startedAtMs' | 'endedAtMs'>): Promise<void> {
  return reportCall(orgId, { ...report, transferred: false, inProgress: true }, 1);
}
