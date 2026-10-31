// Frontly's AI receptionist on LiveKit. LiveKit dispatches this agent into a room for each call; it
// asks the Frontly API for that tenant's call (prompt, stages, tools, voice, greeting) and answers
// it. Nothing about a tenant lives here, so a change in the dashboard is live on the next call.

import { type JobContext, ServerOptions, cli, defineAgent, inference, voice } from '@livekit/agents';
import { EnhancerModel, audioEnhancement } from '@livekit/plugins-ai-coustics';
import { ParticipantKind } from '@livekit/rtc-node';
import dotenv from 'dotenv';
import { SipClient } from 'livekit-server-sdk';
import { fileURLToPath } from 'node:url';
import { type AgentConfig, type CallInfo, fetchAgentConfig, fetchAgentConfigByNumber } from './frontly.ts';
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
    const call: CallInfo = {
      orgId: 0,
      callId: ctx.room.name || ctx.job.id,
      // From the phone network, never the model: the caller's number, and the one they dialled.
      fromNumber: caller.attributes['sip.phoneNumber'] || undefined,
      toNumber: caller.attributes['sip.trunkPhoneNumber'] || undefined,
    };

    const config = await configForCall(ctx.job.metadata, call.toNumber);
    if (!config) {
      console.warn(`[${call.callId}] no organization answers ${call.toNumber ?? 'this room'}; ending the call`);
      const session = createSession(FALLBACK_MODELS, 'en');
      await session.start({ agent: voice.Agent.create({ instructions: 'Say only what you are given to say.' }), room: ctx.room });
      await session.say('Sorry, this number is not in service. Goodbye.', { allowInterruptions: false }).waitForPlayout();
      await ctx.deleteRoom();
      return;
    }
    call.orgId = config.organizationId;
    console.info(`[${call.callId}] answering for ${config.organizationName} (org ${call.orgId})` +
      (call.toNumber ? `, dialled ${call.toNumber}` : ''));

    const session = createSession(config.models, config.language.split('-')[0]!.toLowerCase());

    // One line per model call, for tuning latency and the prompt size Retell-style token surcharges
    // would bill on: time to first token, time to first audio, and how long end-of-turn waited.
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

    await session.start({
      agent: config.allowed
        ? createStageAgent(config, config.startStage, controls)
        : voice.Agent.create({ instructions: config.generalPrompt }),
      room: ctx.room,
      inputOptions: {
        // Works on phone audio as well as a browser's microphone.
        noiseCancellation: audioEnhancement({ model: EnhancerModel.QuailVfS }),
      },
    });

    if (!config.allowed) {
      // The account may not take calls. The model apologises in its own words, then the call ends.
      await session
        .generateReply({ instructions: config.refusalInstructions ?? undefined, allowInterruptions: false })
        .waitForPlayout();
      await ctx.deleteRoom();
      return;
    }

    // Word for word, exactly as the tenant wrote it — never paraphrased by the model.
    session.say(config.greeting);
  },
});

/**
 * The tenant this call is for, and its config: named by the room's dispatch metadata
 * ({"orgId": n}) on a browser test call, found by the dialled number on a phone call, or
 * DEFAULT_ORG_ID for a room opened by hand while developing. Null when nobody answers the number.
 */
async function configForCall(metadata: string | undefined, dialed: string | undefined): Promise<AgentConfig | null> {
  let orgId = 0;
  try {
    orgId = Number(JSON.parse(metadata || '{}').orgId) || 0;
  } catch {
    // Not JSON: not a test call.
  }
  if (Number.isInteger(orgId) && orgId > 0) return fetchAgentConfig(orgId);
  if (dialed) return fetchAgentConfigByNumber(dialed);

  const fallback = Number(process.env.DEFAULT_ORG_ID);
  return Number.isInteger(fallback) && fallback > 0 ? fetchAgentConfig(fallback) : null;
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

  return {
    call,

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
      await sip.transferSipParticipant(ctx.room.name!, phoneCaller.identity, `tel:${to}`);
      return 'The caller has been transferred.';
    },
  };
}

cli.runApp(
  new ServerOptions({
    agent: fileURLToPath(import.meta.url),
    // Explicit dispatch: the agent joins only the rooms it is sent to, by a test-session token now
    // and by the phone numbers' dispatch rule later.
    agentName: process.env.AGENT_NAME || 'frontly-receptionist',
  }),
);
