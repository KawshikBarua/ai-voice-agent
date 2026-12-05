// The receptionist as LiveKit agents: one agent per stage of the call (triage, scheduling, booking,
// an existing booking), each with the tenant's prompt for that stage and only the tools it needs.
// Moving between stages is a handoff the model makes by calling a go_to_<stage> tool, worded with
// the stage edges the API's call flow defines — both come from the API's
// CallFlowBuilder.

import { llm, voice } from '@livekit/agents';
import { agentSpokeSinceCaller, holdLines } from './conversation.ts';
import { type AgentConfig, type CallInfo, type ToolConfig, callTool } from './frontly.ts';

/** How a stage agent reaches beyond the conversation: the call it is on, and hanging up or
 * transferring it. */
export interface CallControls {
  call: CallInfo;
  /** Whether the caller was handed to a person: how the call is filed once it ends. */
  transferred: boolean;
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
    onEnter: history
      ? (ctx) => {
          ctx.session.generateReply();
        }
      : undefined,
  });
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
          const run = () => callTool(controls.call, tool.name, args);
          // The tests (and any caller without a live session) pass a bare context with no filler.
          const ctx = options?.ctx as voice.RunContext | undefined;
          try {
            const reply = typeof ctx?.filler === 'function'
              ? await ctx.filler(holdSource(ctx, tool), HOLD_TIMING, run)
              : await run();
            console.info(`[${controls.call.callId}] tool ${tool.name} ${JSON.stringify(args)} -> ` +
              `${reply.length} chars in ${Date.now() - started} ms`);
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
 * When the hold lines play: the first a moment after the agent has gone quiet with the tool still
 * running, so a quick lookup passes with no line at all; then again every few seconds while the
 * wait goes on. Anything the caller says resets the clock, so a line never talks over them.
 */
const HOLD_TIMING = { delay: 350, interval: 4_000, maxSteps: 3 } as const;

/**
 * The hold lines for one run of a tool. The first is skipped when the model already said something
 * like "let me check" itself before calling the tool; the follow-ups still play if the wait drags
 * on. They are kept out of the conversation the model sees, so it never thinks it promised more.
 */
function holdSource(ctx: voice.RunContext, tool: ToolConfig) {
  const lines = holdLines(tool);
  let tick = 0;
  return () => {
    const step = tick++;
    if (step === 0 && agentSpokeSinceCaller(ctx.session.history.items)) return null;
    return ctx.session.say(lines[Math.min(step, lines.length - 1)]!, { addToChatCtx: false });
  };
}
