// Frontly's AI receptionist on LiveKit. LiveKit dispatches this agent into a room for each call; it
// asks the Frontly API for that tenant's call (prompt, stages, tools, voice, greeting) and answers
// it. Nothing about a tenant lives here, so a change in the dashboard is live on the next call.

import { type JobContext, ServerOptions, cli, defineAgent, inference, voice } from '@livekit/agents';
import { EnhancerModel, audioEnhancement } from '@livekit/plugins-ai-coustics';
import { ParticipantKind, RoomEvent } from '@livekit/rtc-node';
import dotenv from 'dotenv';
import { SipClient } from 'livekit-server-sdk';
import { availableParallelism } from 'node:os';
import { fileURLToPath } from 'node:url';
import { summarizeCall, transcriptOf, uploadRecording } from './call-report.ts';
import { type AgentConfig, type CallInfo, configForCall, reportCall } from './frontly.ts';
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

    const config = await configForCall({
      metadata: ctx.job.metadata,
      dialed: call.toNumber,
      isPhoneCall: caller.kind === ParticipantKind.SIP,
    });
    if (!config) {
      console.warn(`[${call.callId}] no organization answers ${call.toNumber ?? 'this call, which has no dialled number'}; ending the call`);
      const session = createSession(FALLBACK_MODELS, 'en');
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
      const session = createSession(config.models, config.language.split('-')[0]!.toLowerCase());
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

    const session = createSession(config.models, config.language.split('-')[0]!.toLowerCase());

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

    const controls = callControls(ctx, session, call);
    hangUpOnSilence(session, controls);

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

    // Word for word, exactly as the tenant wrote it — never paraphrased by the model.
    session.say(config.greeting);
  },
});

/**
 * Reports the call to the Frontly API once it is over: when it ended, what was said, a summary, and
 * the recording if there is somewhere to keep it. The caller is measured from when they joined to when
 * they left, not to when this runs, which can be seconds later.
 */
function reportWhenOver(ctx: JobContext, session: voice.AgentSession, config: AgentConfig, call: CallInfo,
  controls: CallControls, callerIdentity: string, startedAtMs: number) {
  let endedAtMs = 0;
  const callOver = () => { endedAtMs ||= Date.now(); };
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
      callId: call.callId,
      fromNumber: call.fromNumber,
      // A phone call always knows the number it dialled.
      webCall: !call.toNumber,
      startedAtMs,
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

/** Words that close a call, in what the agent last said. */
const GOODBYE = /\b(good ?bye|bye|have a (great|good|lovely|nice|wonderful)( rest of your)? (day|evening|night|weekend))\b/i;

/**
 * Ends a call the caller has gone quiet on. LiveKit marks the caller away after a stretch of
 * silence; the first time, the agent asks whether they are still there, and a second silence ends
 * the call. Silence straight after the agent's goodbye ends it at once — the model does not always
 * call end_call, and an open line keeps costing minutes.
 */
function hangUpOnSilence(session: voice.AgentSession, controls: CallControls) {
  let lastAgentWords = '';
  let askedIfThere = false;

  session.on(voice.AgentSessionEventTypes.ConversationItemAdded, ({ item }) => {
    if (item.type === 'message' && item.role === 'assistant') lastAgentWords = item.textContent ?? '';
  });
  session.on(voice.AgentSessionEventTypes.UserStateChanged, (event) => {
    if (event.newState === 'speaking') askedIfThere = false;
    if (event.newState !== 'away') return;

    if (askedIfThere || GOODBYE.test(lastAgentWords)) {
      console.info(`[${controls.call.callId}] caller silent${askedIfThere ? ' after a check' : ' after goodbye'}; ending the call`);
      controls.endCall();
      return;
    }
    askedIfThere = true;
    session.generateReply({ instructions: 'The caller has gone quiet. Ask briefly whether they are still there.' });
  });
}

function createSession(models: AgentConfig['models'], language: string): voice.AgentSession {
  return new voice.AgentSession({
    stt: new inference.STT({ model: models.stt as SttModel, language: language as SttLanguage }),
    llm: new inference.LLM({ model: models.llm as LlmModel }),
    tts: new inference.TTS({ model: models.tts as TtsModel, voice: models.voice, language }),
    turnHandling: {
      turnDetection: new inference.TurnDetector(),
      preemptiveGeneration: { enabled: true },
    },
  });
}

function callControls(ctx: JobContext, session: voice.AgentSession, call: CallInfo): CallControls {
  let ending = false;
  let hungUp = false;
  const hangUp = () => {
    if (hungUp) return;
    hungUp = true;
    // Deleting the room ends the call for everyone in it, a phone caller included.
    ctx.deleteRoom().catch((error) => console.error('Could not hang up', error));
  };

  const controls: CallControls = {
    call,
    transferred: false,

    endCall() {
      if (ending) return;
      ending = true;
      // The goodbye is said in the same turn as end_call, so hang up once the agent is back to
      // listening: after the goodbye has played out, or straight away if there was nothing to say.
      if (session.agentState === 'listening') hangUp();
      session.on(voice.AgentSessionEventTypes.AgentStateChanged, (event) => {
        if (event.newState === 'listening') hangUp();
      });
      setTimeout(hangUp, 8_000);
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
