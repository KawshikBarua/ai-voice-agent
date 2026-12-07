// The longest a call may run. Without a limit, a caller who keeps talking, or hold music the agent hears
// as speech, keeps the line open, and the tenant's minutes and this platform's model costs running, for
// as long as it lasts.

import type { llm } from '@livekit/agents';
import { TIME_LIMIT_FAREWELL, WRAP_UP_NOTE, WRAP_UP_NOTICE_MS, maxCallMs } from './conversation.ts';
import type { CallControls } from './receptionist.ts';

/** What the limit needs from the call's session: the agent speaking now, and its conversation. */
export interface LimitedSession {
  readonly currentAgent: {
    readonly chatCtx: { copy(): llm.ChatContext };
    updateChatCtx(chatCtx: llm.ChatContext): Promise<void>;
  };
}

/** What the limit needs from the job: somewhere to stop its timers once the call is over. */
export interface ShutdownHooks {
  addShutdownCallback(callback: () => Promise<void>): void;
}

/**
 * Ends a call at the time limit (MAX_CALL_MINUTES, 10 by default), counted from when the caller joined.
 *
 * A minute before, the model is told to wrap up, so a caller in the middle of a booking can finish it.
 * At the limit the agent finishes what it is saying, says the call has reached its time limit, and
 * hangs up; a goodbye it has just said itself is not followed by a second one.
 */
export function hangUpAtTimeLimit(job: ShutdownHooks, session: LimitedSession,
  controls: Pick<CallControls, 'call' | 'endCall'>, startedAtMs: number,
  limitMs = maxCallMs(process.env.MAX_CALL_MINUTES)): void {
  const callId = controls.call.callId;
  const remainingMs = () => startedAtMs + limitMs - Date.now();

  const wrapUp = setTimeout(async () => {
    try {
      const agent = session.currentAgent;
      const chatCtx = agent.chatCtx.copy();
      chatCtx.addMessage({ role: 'system', content: WRAP_UP_NOTE });
      await agent.updateChatCtx(chatCtx);
      console.info(`[${callId}] one minute left; the model was told to wrap up`);
    } catch (error) {
      // The limit still ends the call; this only makes the ending gentler.
      console.warn(`[${callId}] could not tell the model the call is nearly over: ${error}`);
    }
  }, Math.max(0, remainingMs() - WRAP_UP_NOTICE_MS));

  const limit = setTimeout(() => {
    console.info(`[${callId}] reached the ${limitMs / 60_000}-minute limit; ending the call`);
    controls.endCall({ force: true, farewell: TIME_LIMIT_FAREWELL });
  }, Math.max(0, remainingMs()));

  job.addShutdownCallback(async () => {
    clearTimeout(wrapUp);
    clearTimeout(limit);
  });
}
