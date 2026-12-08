// Frontly's AI receptionist on LiveKit. LiveKit dispatches this agent into a room for each call; it
// asks the Frontly API for that tenant's call (prompt, stages, tools, voice, greeting) and answers
// it. Nothing about a tenant lives here, so a change in the dashboard is live on the next call.

import { type JobContext, ServerOptions, cli, defineAgent, inference, llm, voice } from '@livekit/agents';
import { EnhancerModel, audioEnhancement } from '@livekit/plugins-ai-coustics';
import { ParticipantKind, RoomEvent } from '@livekit/rtc-node';
import dotenv from 'dotenv';
import { SipClient } from 'livekit-server-sdk';
import { availableParallelism } from 'node:os';
import { fileURLToPath } from 'node:url';
import { summarizeCall, transcriptOf, uploadRecording } from './call-report.ts';
import { hangUpAtTimeLimit } from './call-limit.ts';
import { FAREWELL, SILENT_FAREWELL, TROUBLE_MESSAGE, callerSoundsFinished, saidGoodbye } from './conversation.ts';
import {
  type AgentConfig, type CallInfo, OUTAGE_MESSAGE, PROGRESS_INTERVAL_MS, configForCall, openingLine, reportCall,
  reportCallProgress,
} from './frontly.ts';
import { EXPRESSIVE, llmOptionsFor, ttsVoiceFor } from './models.ts';
import { type CallControls, createStageAgent } from './receptionist.ts';

dotenv.config({ path: '.env.local', quiet: true });

// The model ids come from the API at run time; the SDK types them as the closed lists it knows.
type SttModel = NonNullable<ConstructorParameters<typeof inference.STT>[0]>['model'];
type SttLanguage = NonNullable<ConstructorParameters<typeof inference.STT>[0]>['language'];
type LlmModel = ConstructorParameters<typeof inference.LLM>[0]['model'];
type TtsModel = ConstructorParameters<typeof inference.TTS>[0]['model'];

/** What a call to a number nobody has is answered with: there is no tenant to take models from. */
const FALLBACK_MODELS: AgentConfig['models'] = {
  stt: 'deepgram/nova-3',
  llm: 'google/gemini-3-flash',
  tts: 'deepgram/aura-2',
  voice: 'athena',
};

export default defineAgent({
  entry: async (ctx: JobContext) => {
    // Joined first, because on a phone call the caller is who says whose call this is: the number
    // they dialled is the only thing that tells one tenant's number from another's.
    await ctx.connect();
    const caller = await ctx.waitForParticipant();
    const startedAtMs = Date.now();
    const phoneCall = caller.kind === ParticipantKind.SIP;
    const call: CallInfo = {
      orgId: 0,
      callId: ctx.room.name || ctx.job.id,
      // From the phone network, never the model: the caller's number, and the one they dialled.
      fromNumber: caller.attributes['sip.phoneNumber'] || undefined,
      toNumber: caller.attributes['sip.trunkPhoneNumber'] || undefined,
    };

    // What the phone network told us about this call: it decides the tenant, so it is worth seeing.
    const sipAttributes = Object.entries(caller.attributes).filter(([name]) => name.startsWith('sip.'));
    if (sipAttributes.length)
      console.info(`[${call.callId}] ${sipAttributes.map(([name, value]) => `${name}=${value}`).join(' ')}`);

    let config: AgentConfig | null;
    try {
      config = await configForCall({
        metadata: ctx.job.metadata,
        dialed: call.toNumber,
        isPhoneCall: phoneCall,
      });
    } catch (error) {
      // The API could not be reached (its tunnel is down, the PC it runs on is asleep) or refused us.
      // The caller is on the line either way, so they are answered and told to call back, rather than
      // left listening to ringing while this job dies. Not reported: no tenant served this call.
      console.error(`[${call.callId}] could not load the call config for ${call.toNumber ?? 'this call'}; ` +
        'answering with the outage message', error);
      const session = createSession(FALLBACK_MODELS, 'en', phoneCall);
      await session.start({ agent: voice.Agent.create({ instructions: 'Say only what you are given to say.' }), room: ctx.room });
      await session.say(OUTAGE_MESSAGE, { allowInterruptions: false }).waitForPlayout();
      await ctx.deleteRoom();
      return;
    }
    if (!config) {
      console.warn(`[${call.callId}] no organization answers ${call.toNumber ?? 'this call, which has no dialled number'}; ending the call`);
      const session = createSession(FALLBACK_MODELS, 'en', phoneCall);
      await session.start({ agent: voice.Agent.create({ instructions: 'Say only what you are given to say.' }), room: ctx.room });
      await session.say('Sorry, this number is not in service. Goodbye.', { allowInterruptions: false }).waitForPlayout();
      await ctx.deleteRoom();
      return;
    }
    call.orgId = config.organizationId;

    if (!config.allowed) {
      // The account may not take calls (the API logs why). Said word for word: asked to apologise in
      // its own words on top of the tenant's prompt, the model greeted the caller as usual and the call
      // then ended with no explanation. A refused call is not reported, so nobody is promised a call back.
      console.warn(`[${call.callId}] ${config.organizationName} (org ${call.orgId}) may not take calls; ending the call`);
      const session = createSession(config.models, config.language.split('-')[0]!.toLowerCase(), phoneCall);
      await session.start({ agent: voice.Agent.create({ instructions: 'Say only what you are given to say.' }), room: ctx.room });
      await session
        .say(`Thanks for calling ${config.organizationName}. Sorry, we can't take your call right now. ` +
          'Please try again later. Goodbye.', { allowInterruptions: false })
        .waitForPlayout();
      await ctx.deleteRoom();
      return;
    }

    console.info(`[${call.callId}] answering for ${config.organizationName} (org ${call.orgId})` +
      (call.toNumber ? `, dialled ${call.toNumber}` : ''));

    const language = config.language.split('-')[0]!.toLowerCase();
    const session = createSession(config.models, language, phoneCall);

    // One line per model call, for tuning latency and prompt size: time to first token, time to
    // first audio, and how long end-of-turn waited.
    session.on(voice.AgentSessionEventTypes.MetricsCollected, ({ metrics }) => {
      if (metrics.type === 'llm_metrics')
        console.info(`[${call.callId}] llm first token ${Math.round(metrics.ttftMs)} ms, done ${Math.round(metrics.durationMs)} ms, ` +
          `${metrics.promptTokens} prompt tokens (${metrics.promptCachedTokens} cached), ${metrics.completionTokens} out`);
      else if (metrics.type === 'tts_metrics')
        console.info(`[${call.callId}] tts first audio ${Math.round(metrics.ttfbMs)} ms`);
      else if (metrics.type === 'eou_metrics')
        console.info(`[${call.callId}] end of turn after ${Math.round(metrics.endOfUtteranceDelayMs)} ms`);
    });

    const words = trackWords(session);
    const controls = callControls(ctx, session, call, words, phoneCall);
    hangUpOnSilence(session, controls, words);
    hangUpAtTimeLimit(ctx, session, controls, startedAtMs);

    reportWhenOver(ctx, session, config, call, controls, caller.identity, startedAtMs);

    await session.start({
      agent: createStageAgent(config, config.startStage, controls),
      room: ctx.room,
      // Kept only when there is somewhere to put it. Unset, this follows the project's own setting.
      record: process.env.RECORDING_S3_BUCKET ? true : undefined,
      inputOptions: {
        // Works on phone audio as well as a browser's microphone.
        noiseCancellation: audioEnhancement({ model: EnhancerModel.QuailVfS }),
      },
    });

    // The agent speaks first, word for word as the tenant wrote it — never paraphrased by the model.
    // Not interruptible: a caller saying "hello?" as the line connects would otherwise cut it off
    // after a word, and the model would answer the "hello" without ever saying whose business this is.
    // Anything said over it is still heard, and answered once the greeting has finished: the session
    // keeps that audio (discardAudioIfUninterruptible: false) rather than dropping it.
    session.say(openingLine(config), { allowInterruptions: false });

    await startThinkingSound(ctx, session, call);
  },
});

/**
 * A quiet keyboard sound while the agent is working out a reply or waiting on a tool, the way a
 * receptionist is heard typing. Silence on a phone line reads as a dropped call; this tells the caller
 * someone is still there. Off with THINKING_SOUND=off.
 */
async function startThinkingSound(ctx: JobContext, session: voice.AgentSession, call: CallInfo) {
  if ((process.env.THINKING_SOUND ?? '').trim().toLowerCase() === 'off') return;
  const player = new voice.BackgroundAudioPlayer({
    thinkingSound: [
      { source: voice.BuiltinAudioClip.KEYBOARD_TYPING, volume: 0.3, probability: 0.5 },
      { source: voice.BuiltinAudioClip.KEYBOARD_TYPING2, volume: 0.3, probability: 0.5 },
    ],
  });
  try {
    await player.start({ room: ctx.room, agentSession: session });
    ctx.addShutdownCallback(() => player.close());
  } catch (error) {
    // A nicety: the call goes on without it.
    console.warn(`[${call.callId}] no thinking sound: ${error}`);
  }
}

/** What has been said so far, as the rules for ending a call need it. */
interface CallWords {
  /** The caller's latest words. */
  caller: string;
  /** What the agent said just before them: the question they were answering. */
  agentBeforeCaller: string;
  /** The agent's latest words. */
  lastAgent: string;
  /** Everything the agent has said since the caller last spoke. */
  agentSinceCaller: string;
  /** How many times the caller has spoken. */
  callerTurns: number;
}

function trackWords(session: voice.AgentSession): CallWords {
  const words: CallWords = { caller: '', agentBeforeCaller: '', lastAgent: '', agentSinceCaller: '', callerTurns: 0 };
  session.on(voice.AgentSessionEventTypes.ConversationItemAdded, ({ item }) => {
    if (item.type !== 'message') return;
    const text = item.textContent?.trim();
    if (!text) return;
    if (item.role === 'user') {
      words.agentBeforeCaller = words.lastAgent;
      words.caller = text;
      words.agentSinceCaller = '';
      words.callerTurns++;
    } else if (item.role === 'assistant') {
      words.lastAgent = text;
      words.agentSinceCaller = `${words.agentSinceCaller} ${text}`.trim();
    }
  });
  return words;
}

/**
 * Reports the call to the Frontly API while it runs and once it is over.
 *
 * While it runs: at once, then every half minute, with its length so far. The call is on record from
 * its first moment, its minutes count while it is still going, and if the report at the end never gets
 * through, the API closes the call at the length last sent rather than losing it.
 *
 * Once it is over: when it ended, what was said, a summary, and the recording if there is somewhere to
 * keep it. The caller is measured from when they joined to when they left, not to when this runs, which
 * can be seconds later.
 */
function reportWhenOver(ctx: JobContext, session: voice.AgentSession, config: AgentConfig, call: CallInfo,
  controls: CallControls, callerIdentity: string, startedAtMs: number) {
  const about = { callId: call.callId, fromNumber: call.fromNumber, webCall: !call.toNumber, startedAtMs };
  let endedAtMs = 0;

  const reportProgress = () => {
    if (endedAtMs) return;
    reportCallProgress(call.orgId, { ...about, endedAtMs: Date.now() })
      .catch((error) => console.warn(`[${call.callId}] could not report the call in progress: ${error}`));
  };
  reportProgress();
  const progress = setInterval(reportProgress, PROGRESS_INTERVAL_MS);

  const callOver = () => {
    endedAtMs ||= Date.now();
    clearInterval(progress);
  };
  ctx.room.on(RoomEvent.ParticipantDisconnected, (participant) => {
    if (participant.identity === callerIdentity) callOver();
  });
  ctx.room.on(RoomEvent.Disconnected, callOver);

  // The history is complete, and the recording written, only once the session has closed.
  const closed = new Promise<void>((resolve) => session.once(voice.AgentSessionEventTypes.Close, () => resolve()));

  ctx.addShutdownCallback(async () => {
    callOver();
    await Promise.race([closed, new Promise((resolve) => setTimeout(resolve, 5_000))]);

    const transcript = transcriptOf(session.history.items);
    const [summary, recordingUrl] = await Promise.all([
      summarizeCall(transcript, config.models.llm as LlmModel).catch((error) => {
        console.warn(`[${call.callId}] no summary: ${error}`);
        return undefined;
      }),
      uploadRecording(ctx.sessionDirectory, call).catch((error) => {
        console.warn(`[${call.callId}] recording not kept: ${error}`);
        return undefined;
      }),
    ]);

    await reportCall(call.orgId, {
      ...about,
      endedAtMs,
      transferred: controls.transferred,
      transcript,
      summary,
      recordingUrl,
    }).catch((error) => console.error(`[${call.callId}] could not report the call`, error));
    console.info(`[${call.callId}] reported: ${Math.round((endedAtMs - startedAtMs) / 1000)} s` +
      (summary ? ', with summary' : '') + (recordingUrl ? ', with recording' : ''));
  });
}

/**
 * Ends a call the caller has gone quiet on. LiveKit marks the caller away after 15 seconds in which
 * nobody speaks; the first time, the agent asks whether they are still there, and a second silence
 * ends the call with a short goodbye. Silence straight after the agent's own goodbye ends it at once —
 * the model does not always call end_call, and an open line keeps costing minutes.
 */
function hangUpOnSilence(session: voice.AgentSession, controls: CallControls, words: CallWords) {
  let askedIfThere = false;

  session.on(voice.AgentSessionEventTypes.UserStateChanged, (event) => {
    if (event.newState === 'speaking') askedIfThere = false;
    if (event.newState !== 'away') return;

    if (askedIfThere || saidGoodbye(words.lastAgent)) {
      console.info(`[${controls.call.callId}] caller silent${askedIfThere ? ' after a check' : ' after goodbye'}; ending the call`);
      controls.endCall({ force: true, farewell: SILENT_FAREWELL });
      return;
    }
    askedIfThere = true;
    try {
      session.generateReply({ instructions: 'The caller has gone quiet. Ask briefly whether they are still there.' });
    } catch (error) {
      // The session is already closing; the call is ending anyway.
      console.warn(`[${controls.call.callId}] could not check on a silent caller: ${error}`);
    }
  });
}

/** The model to try when the call's own language model fails or does not answer. */
const BACKUP_LLM = (process.env.BACKUP_LLM ?? 'openai/gpt-4.1-mini').trim();

/**
 * The call's language model, with a second one behind it. A model that errors or does not start
 * answering within five seconds is skipped for the backup straight away, instead of being retried for
 * up to half a minute of silence — long enough for the caller to give up — or closing the call.
 * BACKUP_LLM=none turns the backup off.
 */
function createLlm(model: string): llm.LLM {
  const primary = new inference.LLM({ model: model as LlmModel, modelOptions: llmOptionsFor(model) });
  if (!BACKUP_LLM || BACKUP_LLM === 'none' || BACKUP_LLM === model) return primary;
  return new llm.FallbackAdapter({
    llms: [primary, new inference.LLM({ model: BACKUP_LLM as LlmModel, modelOptions: llmOptionsFor(BACKUP_LLM) })],
    attemptTimeout: 5,
    maxRetryPerLLM: 0,
  });
}

/**
 * One call's session. The turn-taking settings are tuned for a phone line:
 *
 * - The pause that ends a caller's turn adapts to how this caller speaks (dynamic endpointing),
 *   from 0.3 s up to 2.2 s while they are clearly mid-sentence, rather than a fixed half-second floor.
 * - The reply is drafted while the caller may still be finishing (preemptive generation), so it is
 *   ready the moment the turn ends. Only the text: speaking a draft early (preemptive TTS) saves about
 *   a tenth of a second but pays for audio every time the caller carries on and the draft is thrown
 *   away, and speech is the largest cost of a call.
 * - Barge-in takes 0.4 s of speech, and backchannels ("mm-hm", "yeah") are told apart from real
 *   interruptions; a cough or line noise that stops the agent lets it carry on after 1.2 s.
 * - What a caller says over the uninterruptible greeting is kept and answered, not thrown away.
 * - No echo-cancellation warm-up on a phone call: there is no speaker and microphone to echo
 *   between, and the warm-up would ignore a caller who talks in the first three seconds.
 */
function createSession(models: AgentConfig['models'], language: string, phoneCall: boolean): voice.AgentSession {
  return new voice.AgentSession({
    stt: new inference.STT({ model: models.stt as SttModel, language: language as SttLanguage }),
    llm: createLlm(models.llm),
    tts: new inference.TTS({ model: models.tts as TtsModel, voice: ttsVoiceFor(models), language }),
    expressive: EXPRESSIVE,
    ...(phoneCall ? { aecWarmupDuration: null } : {}),
    turnHandling: {
      turnDetection: new inference.TurnDetector(),
      endpointing: { mode: 'dynamic', minDelay: 300, maxDelay: 2_200 },
      interruption: {
        minDuration: 400,
        falseInterruptionTimeout: 1_200,
        resumeFalseInterruption: true,
        discardAudioIfUninterruptible: false,
      },
      preemptiveGeneration: { enabled: true, preemptiveTts: false },
    },
  });
}

/** Resolves once the agent is back to listening — its last words played out — or after `limitMs`. */
function untilListening(session: voice.AgentSession, limitMs: number): Promise<void> {
  if (session.agentState === 'listening') return Promise.resolve();
  return new Promise((resolve) => {
    const done = () => {
      clearTimeout(timer);
      session.off(voice.AgentSessionEventTypes.AgentStateChanged, onChange);
      resolve();
    };
    const onChange = (event: voice.AgentStateChangedEvent) => {
      if (event.newState === 'listening') done();
    };
    const timer = setTimeout(done, limitMs);
    session.on(voice.AgentSessionEventTypes.AgentStateChanged, onChange);
  });
}

function callControls(ctx: JobContext, session: voice.AgentSession, call: CallInfo, words: CallWords,
  phoneCall: boolean): CallControls {
  let ending = false;
  let hungUp = false;
  /** The caller turn at which end_call was last refused; -1 when it never has been. */
  let refusedAtTurn = -1;

  const hangUp = () => {
    if (hungUp) return;
    hungUp = true;
    // Deleting the room ends the call for everyone in it, a phone caller included.
    ctx.deleteRoom().catch((error) => console.error('Could not hang up', error));
  };

  /**
   * Hangs up once the agent has finished speaking, and never on silence: if the last thing the caller
   * heard was not a goodbye — the model called end_call without saying one — a short one is said first.
   * The old fixed 8-second cut-off is gone; it clipped a goodbye whenever the voice was slow to start.
   */
  const finish = async (farewell: string) => {
    await untilListening(session, 20_000);
    if (!hungUp && !saidGoodbye(words.agentSinceCaller)) {
      try {
        await session.say(farewell, { allowInterruptions: false }).waitForPlayout();
      } catch {
        // The session is closing; hang up regardless.
      }
    }
    hangUp();
  };

  // The session can only close on an error once its models have failed again and again. The caller is
  // still on the line at that point, and would otherwise hear nothing until they gave up: they are
  // told, in a fresh session with the fallback voice, and the call ends.
  session.on(voice.AgentSessionEventTypes.Close, (event) => {
    if (event.reason !== voice.CloseReason.ERROR || hungUp) return;
    console.error(`[${call.callId}] the session failed (${event.error?.type ?? 'unknown error'}); ` +
      'apologising and ending the call', event.error);
    void (async () => {
      try {
        const rescue = createSession(FALLBACK_MODELS, 'en', phoneCall);
        await rescue.start({ agent: voice.Agent.create({ instructions: 'Say only what you are given to say.' }), room: ctx.room });
        await Promise.race([
          rescue.say(TROUBLE_MESSAGE, { allowInterruptions: false }).waitForPlayout(),
          new Promise((resolve) => setTimeout(resolve, 15_000)),
        ]);
      } catch (error) {
        console.error(`[${call.callId}] could not apologise to the caller`, error);
      }
      hangUp();
    })();
  });

  const controls: CallControls = {
    call,
    transferred: false,
    heldAtMs: 0,
    handedOverAtMs: 0,

    endCall(options = {}) {
      if (ending) return undefined;
      // A model can call end_call on a caller who is still mid-request — the most common way a call
      // ended "out of nowhere". It is allowed once the caller has said they are done; otherwise it is
      // refused once, and allowed if the model asks again after the caller has spoken since.
      const asksAgain = refusedAtTurn >= 0 && words.callerTurns > refusedAtTurn;
      if (!options.force && !asksAgain && !callerSoundsFinished(words.caller, words.agentBeforeCaller)) {
        refusedAtTurn = words.callerTurns;
        return 'The call stays open: the caller has not said they are finished. Do not say goodbye. ' +
          'Answer what they last said, or ask whether there is anything else you can help with.';
      }
      ending = true;
      void finish(options.farewell ?? FAREWELL);
      return undefined;
    },

    async transfer(to) {
      const phoneCaller = [...ctx.room.remoteParticipants.values()].find((p) => p.kind === ParticipantKind.SIP);
      if (!phoneCaller)
        return 'This is not a phone call, so it cannot be transferred. Offer to take a message so a colleague can call them back.';
      if (!to) return 'There is no number to transfer to. Offer to take a message instead.';

      const sip = new SipClient(
        process.env.LIVEKIT_URL!.replace(/^ws/, 'http'),
        process.env.LIVEKIT_API_KEY,
        process.env.LIVEKIT_API_SECRET,
      );
      try {
        await sip.transferSipParticipant(ctx.room.name!, phoneCaller.identity, `tel:${to}`);
        controls.transferred = true;
        return 'The caller has been transferred.';
      } catch (error) {
        // LiveKit's own phone numbers cannot forward a call yet, and a carrier can refuse one. The
        // caller is still on the line, so the model is told plainly and carries on with them.
        console.error(`[${call.callId}] transfer to ${to} failed`, error);
        return 'The transfer did not go through. Apologise, and offer to take a message so a colleague can call them back.';
      }
    },
  };
  return controls;
}

cli.runApp(
  new ServerOptions({
    agent: fileURLToPath(import.meta.url),
    // Explicit dispatch: the agent joins only the rooms it is sent to, by a test-session token or by
    // the phone numbers' dispatch rule.
    agentName: process.env.AGENT_NAME || 'frontly-receptionist',
    // Every call runs in a process of its own, started ahead of time so a call is picked up at once.
    // LiveKit's default of 10 seconds to start one is too tight on a busy machine: past it the process
    // is thrown away and another started, which keeps the machine busy and leaves calls with no agent.
    initializeProcessTimeout: 60_000,
    numIdleProcesses: Number(process.env.AGENT_IDLE_PROCESSES) || Math.max(1, Math.floor(availableParallelism() / 2)),
  }),
);
