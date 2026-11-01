// The receptionist as LiveKit agents: one agent per stage of the call (triage, scheduling, booking,
// an existing booking), each with the tenant's prompt for that stage and only the tools it needs.
// Moving between stages is a handoff the model makes by calling a go_to_<stage> tool, worded with
// the stage edges the API's call flow defines — both come from the API's
// CallFlowBuilder.

import { llm, voice } from '@livekit/agents';
import { type AgentConfig, type CallInfo, type ToolConfig, callTool } from './frontly.ts';

/** How a stage agent reaches beyond the conversation: the call it is on, and hanging up or
 * transferring it. */
export interface CallControls {
  call: CallInfo;
  /** Whether the caller was handed to a person: how the call is filed once it ends. */
  transferred: boolean;
  /** Hangs up once the agent has finished what it is saying. */
  endCall(): void;
  /** Hands the caller to a person; resolves to what the model should be told. */
  transfer(to: string): Promise<string>;
}

/**
 * The agent for one stage of the call. The tenant's general prompt applies in every stage, with the
 * stage's own prompt after it, so the general prompt stays in force at every stage.
 *
 * `history` is the conversation so far, carried across a handoff so the new stage knows what the
 * caller already said; on entering, the stage answers the request that moved the call along. That
 * reply has to be asked for: the handoff alone leaves the caller in silence, because LiveKit drops
 * the old stage's follow-up once the stage has changed.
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
          return llm.handoff({
            agent: createStageAgent(config, edge.to, controls,
              ctx.session.currentAgent.chatCtx.copy({ excludeInstructions: true })),
            returns: `Moved on to ${edge.to.replaceAll('_', ' ')}.`,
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
      // sometimes says goodbye and leaves the line open.
      'When the caller has nothing more and you say goodbye, call end_call in that same turn.',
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
        execute: async (args) => {
          const started = Date.now();
          try {
            const reply = await callTool(controls.call, tool.name, args);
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
        // Without this the model says goodbye and leaves the line open. Added here rather than in
        // the agent's own rule rather than the API's wording.
        description: `${tool.description} Call it in the same turn as your goodbye; saying goodbye alone does not end the call.`,
        // Returns nothing: a tool with no output asks for no follow-up reply, and the goodbye was
        // said in the same turn. Asking for one made the agent say goodbye twice.
        execute: async () => {
          console.info(`[${controls.call.callId}] end_call`);
          controls.endCall();
          return undefined;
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
