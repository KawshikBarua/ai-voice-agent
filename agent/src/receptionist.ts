// The receptionist as LiveKit agents: one agent per stage of the call (triage, scheduling, booking,
// an existing booking), each with the tenant's prompt for that stage and only the tools it needs.
// Moving between stages is a handoff the model makes by calling a go_to_<stage> tool, worded with
// the stage edges the API's call flow defines — both come from the API's
// CallFlowBuilder.

import { llm, voice } from '@livekit/agents';
import { HANDOFF_LINES, type SpokenItem, callerHeardSince, holdLines } from './conversation.ts';
import { type AgentConfig, type CallInfo, type ToolConfig, callTool } from './frontly.ts';

/** How a stage agent reaches beyond the conversation: the call it is on, and hanging up or
 * transferring it. */
export interface CallControls {
  call: CallInfo;
  /** Whether the caller was handed to a person: how the call is filed once it ends. */
  transferred: boolean;
  /**
   * When a tool's hold line was last said (Unix milliseconds, 0 for never). Hold lines stay out of the
   * conversation, so this is how the next one knows the caller has just heard one.
   */
  heldAtMs: number;
  /** When a hand-over line was last said (Unix milliseconds, 0 for never). */
  handedOverAtMs: number;
  /**
   * Asks to end the call. Undefined means it is ending: the goodbye plays out, then the line drops.
   * A string means it is too soon — the caller has not said they are finished — and is what the
   * model is told instead, so one mistaken end_call cannot cut a caller off mid-request. `force`
   * skips that check (the caller has gone silent); `farewell` is said first if no goodbye was.
   */
  endCall(options?: { force?: boolean; farewell?: string }): string | undefined;
  /** Hands the caller to a person; resolves to what the model should be told. */
  transfer(to: string): Promise<string>;
}

/**
 * The agent for one stage of the call. The tenant's general prompt applies in every stage, with the
 * stage's own prompt after it, so the general prompt stays in force at every stage.
 *
 * `history` is the conversation so far, carried across a handoff so the new stage knows what the
 * caller already said; on entering, the stage answers the request that moved the call along. That
 * reply has to be asked for: the handoff returns nothing to the stage being left, so nothing else
 * would answer it.
 */
export function createStageAgent(config: AgentConfig, stageName: string, controls: CallControls,
  history?: llm.ChatContext): voice.Agent {
  const stage = config.stages.find((s) => s.name === stageName);
  if (!stage) throw new Error(`The call config has no stage named '${stageName}'.`);

  const tools = [
    ...[...config.generalTools, ...stage.tools].map((tool) => functionTool(tool, controls)),
    ...stage.edges.map((edge) =>
      llm.tool({
        name: `go_to_${edge.to}`,
        description: edge.when,
        execute: async (_args, { ctx }) => {
          console.info(`[${controls.call.callId}] stage ${stage.name} -> ${edge.to}`);
          // No `returns`: a handoff that returns text makes the stage being left answer it as well,
          // so the caller heard two replies in a row ("which service?", then "what's the address?")
          // and both were paid for. The new stage alone answers, from its onEnter.
          return llm.handoff({
            agent: createStageAgent(config, edge.to, controls,
              ctx.session.currentAgent.chatCtx.copy({ excludeInstructions: true })),
          });
        },
      }),
    ),
  ];

  return voice.Agent.create({
    instructions: [
      config.generalPrompt,
      stage.prompt,
      `It is now ${config.localTime}.`,
      // Said here as well as in end_call's description: from the description alone the model
      // sometimes says goodbye and leaves the line open, and sometimes ends a call nobody finished.
      'When the caller has nothing more and you say goodbye, call end_call in that same turn. ' +
        'Only end the call once the caller has said they need nothing else, or has said goodbye.',
    ].join('\n\n'),
    tools,
    chatCtx: history,
    onEnter: history ? (ctx) => enterStage(ctx.session, controls) : undefined,
  });
}

/** What a stage needs from the session to speak: what has been said, and saying or generating more. */
export interface StageSession {
  readonly history: { readonly items: readonly SpokenItem[] };
  say(text: string, options: { addToChatCtx: false }): unknown;
  generateReply(): unknown;
}

/**
 * A stage taking over the call: it answers the request that moved the call along. A handoff returns
 * nothing to the stage being left, so nothing else would.
 *
 * That answer is a model call away, often a tool and a second model call too, so unless the caller has
 * heard something since they spoke (the agent's words, or any line of this kind), a short line comes
 * first. On call 1552 a hand-over, a tool and the call after it came to twelve seconds of silence, and the
 * caller's "hello?" cut off the answer just as it was ready. The reply's model call starts at once and
 * runs while the line plays. Kept out of the conversation, so the model never thinks it promised more.
 */
export function enterStage(session: StageSession, controls: CallControls): void {
  if (!callerHeardSince(session.history.items, Math.max(controls.heldAtMs, controls.handedOverAtMs))) {
    const handoffs = session.history.items.filter((item) => item.type === 'agent_handoff').length;
    controls.handedOverAtMs = Date.now();
    session.say(HANDOFF_LINES[handoffs % HANDOFF_LINES.length]!, { addToChatCtx: false });
  }
  session.generateReply();
}

/**
 * Says a tool's `line`, unless the caller has already heard something since they last spoke: the
 * agent's own words or another tool's hold line. So the caller is never left in silence while the
 * answer is worked out, and never hears the same kind of line twice over. A hand-over line does not
 * hold it back: that one covers the new stage's first model call, this one the call that turns the
 * tool's answer into words, which on call 1552 took four seconds. Kept out of the conversation.
 */
function holdTheLine(session: Pick<StageSession, 'history' | 'say'>, controls: CallControls, line: string): void {
  if (callerHeardSince(session.history.items, controls.heldAtMs)) return;
  controls.heldAtMs = Date.now();
  session.say(line, { addToChatCtx: false });
}

function functionTool(tool: ToolConfig, controls: CallControls) {
  switch (tool.kind) {
    case 'custom':
      return llm.tool({
        name: tool.name,
        description: tool.description,
        parameters: tool.parameters ?? undefined,
        execute: async (args, options) => {
          const started = Date.now();
          // How long the API took, apart from any wait for a hold line to play.
          let answeredMs = 0;
          const request = callTool(controls.call, tool.name, args).then((reply) => {
            answeredMs = Date.now() - started;
            return reply;
          });
          // Awaited below. Without a handler now, a failure while the hold line is being said would be an
          // unhandled rejection, which ends the process and the call with it.
          request.catch(() => undefined);
          // The tests (and any caller without a live session) pass a bare context with no session.
          const ctx = options?.ctx as voice.RunContext | undefined;
          try {
            if (ctx?.session) await sayFirstHoldLine(ctx, controls, tool);
            const reply = typeof ctx?.filler === 'function'
              ? await ctx.filler(laterHoldLines(ctx, controls, tool), HOLD_TIMING, () => request)
              : await request;
            console.info(`[${controls.call.callId}] tool ${tool.name} ${JSON.stringify(args)} -> ` +
              `${reply.length} chars in ${answeredMs} ms`);
            return reply;
          } catch (error) {
            console.error(error);
            // Read by the model, which then tells the caller in its own words.
            throw new llm.ToolError(
              'That system is not answering right now. Apologise, and offer to take a message so someone can follow up.',
            );
          }
        },
      });

    case 'end_call':
      return llm.tool({
        name: tool.name,
        // Without this the model says goodbye and leaves the line open, or ends a call the caller
        // was still in the middle of. Added here rather than in the API's wording.
        description: `${tool.description} Call it in the same turn as your goodbye; saying goodbye alone does not end ` +
          'the call. Only call it once the caller has said they need nothing else, or has said goodbye.',
        // Nothing comes back when the call is ending: a tool with no output asks for no follow-up
        // reply, and the goodbye was said in the same turn (asking for one made the agent say goodbye
        // twice). When it is too soon, the refusal comes back and the model carries on with the caller.
        execute: async () => {
          const refusal = controls.endCall();
          console.info(`[${controls.call.callId}] end_call${refusal ? ' refused: the caller has not said they are finished' : ''}`);
          return refusal;
        },
      });

    case 'transfer_call':
      return llm.tool({
        name: tool.name,
        description: tool.description,
        execute: async () => controls.transfer(tool.transferTo ?? ''),
      });
  }
}

/**
 * The tool's first hold line ("let me have a look"), unless the caller has heard something since they
 * spoke. However quick the tool, its answer needs another model call before anything can be said, so
 * the line no longer waits to see whether the tool itself is slow: a 70 ms lookup used to pass with no
 * line at all, followed by seconds of silence while the answer was worked out.
 *
 * It waits only for whatever the model said before calling the tool to finish playing, so a "let me
 * check" of its own is never followed by a second one. It is queued before the tool's result is handed
 * back, so it plays ahead of the answer, and the answer's model call runs while it plays.
 */
async function sayFirstHoldLine(ctx: voice.RunContext, controls: CallControls, tool: ToolConfig) {
  try {
    if (typeof ctx.waitForPlayout === 'function') await ctx.waitForPlayout();
  } catch {
    // No step of the model's to wait for: nothing was said before the tool.
  }
  try {
    holdTheLine(ctx.session, controls, holdLines(tool)[0]!);
  } catch (error) {
    // A nicety: the tool's answer still goes back to the model.
    console.warn(`[${controls.call.callId}] no hold line for ${tool.name}: ${error}`);
  }
}

/**
 * When the later hold lines play, for a tool that really is slow: once the agent has been quiet for a
 * couple of seconds with the tool still running, and again a few seconds after that. Anything the
 * caller says resets the clock, so a line never talks over them.
 */
const HOLD_TIMING = { delay: 2_500, interval: 4_000, maxSteps: 2 } as const;

/** The reassurance for a long wait ("it's just coming through"), after the first hold line. */
function laterHoldLines(ctx: voice.RunContext, controls: CallControls, tool: ToolConfig) {
  const lines = holdLines(tool).slice(1);
  let tick = 0;
  return () => {
    controls.heldAtMs = Date.now();
    return ctx.session.say(lines[Math.min(tick++, lines.length - 1)]!, { addToChatCtx: false });
  };
}
