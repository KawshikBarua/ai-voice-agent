// What the agent reads from the words of a call: whether a goodbye has been said, whether the caller
// is actually finished, and what to say while a tool keeps them waiting. Pure functions, so the rules
// that decide when a call may end can be tested without a phone line.

/** Words that close a call, in what the agent said. */
export const GOODBYE =
  /\b(good ?bye|bye( for now)?|take care|have a (great|good|lovely|nice|wonderful)( rest of your)? (day|evening|night|weekend|one))\b/i;

/** Whether these words close the call. */
export const saidGoodbye = (text: string | undefined): boolean => GOODBYE.test(text ?? '');

/** The caller saying, in so many words, that they have what they need. */
const CALLER_DONE =
  /\b(that'?s (all|it|everything)|that('?ll| will) be (all|it)|nothing else|i'?m (good|fine|all set|sorted)|all (set|good|sorted)|good ?bye|bye|cheers|talk (to you )?(later|soon)|have a (good|great|nice|lovely))\b/i;

/** The agent's closing question. */
const ASKED_ANYTHING_ELSE = /\b(anything else|something else|else i can (help|do)|help (you )?with anything)\b/i;

/** A plain "no" to that question. */
const DECLINED = /^\s*(no|nope|nah|not really|no thanks|no thank you|no,)\b/i;

/**
 * Whether the caller has said they are finished, so ending the call now would not cut them off.
 *
 * Either they said so outright ("that's all, thanks", "bye"), or they thanked the agent and said
 * little else ("okay, thank you so much"), or they answered the agent's "anything else?" with a no.
 * Anything else means they may still be mid-request, and the call stays open.
 */
export function callerSoundsFinished(callerWords: string | undefined, agentWords: string | undefined): boolean {
  const said = (callerWords ?? '').trim();
  if (!said) return false;
  if (CALLER_DONE.test(said)) return true;
  if (/\bthank(s| you)\b/i.test(said) && said.split(/\s+/).length <= 6) return true;
  return ASKED_ANYTHING_ELSE.test(agentWords ?? '') && DECLINED.test(said);
}

/** Said when the call ends and the agent's last words were not already a goodbye. */
export const FAREWELL = 'Thanks for calling. Take care, bye now.';

/** Said before hanging up on a caller who stayed silent after being asked if they were there. */
export const SILENT_FAREWELL = "I'll let you go for now. Feel free to call back any time. Bye now.";

/** Said once the call can no longer be handled, before it ends. */
export const TROUBLE_MESSAGE =
  "Sorry, I'm having trouble on my end and can't help right now. Please call back in a few minutes. Bye for now.";

/** Calls end on their own after this many minutes unless MAX_CALL_MINUTES says otherwise. */
export const DEFAULT_MAX_CALL_MINUTES = 10;

/**
 * The longest a call may run, in milliseconds, from MAX_CALL_MINUTES. Without a limit, a caller who
 * keeps talking, or hold music the agent hears as speech, keeps the line open and the minutes
 * running for as long as it lasts. Anything that is not a positive number gives the default.
 */
export function maxCallMs(setting: string | undefined): number {
  const minutes = Number(setting?.trim() || NaN);
  return (Number.isFinite(minutes) && minutes > 0 ? minutes : DEFAULT_MAX_CALL_MINUTES) * 60_000;
}

/** How long before the limit the model is told to start wrapping up. */
export const WRAP_UP_NOTICE_MS = 60_000;

/** What the model is told a minute before the limit, so the caller is not cut off mid-booking. */
export const WRAP_UP_NOTE =
  'About one minute of this call is left: calls end automatically at the time limit. Finish what the ' +
  'caller is doing now, such as confirming a booking or taking a message, and do not start anything new. ' +
  'If they have more to ask, tell them briefly that they are welcome to call back.';

/** Said as the time limit ends the call, unless the agent has just said goodbye itself. */
export const TIME_LIMIT_FAREWELL =
  "I'm sorry, we've reached the time limit for this call. Please call back if there's anything else. Goodbye.";

/** The first phrase in quotes in a line of text: `like 'let me have a look' — one short phrase`. */
function quotedPhrase(text: string | null | undefined): string | undefined {
  const match = /(?:^|\s)['‘"“](.+?)['’"”](?=\s|[—–,.;:!?]|$)/.exec(text ?? '');
  const phrase = match?.[1]?.trim();
  if (!phrase || phrase.length > 60) return undefined;
  const sentence = phrase[0]!.toUpperCase() + phrase.slice(1);
  return /[.!?]$/.test(sentence) ? sentence : `${sentence}.`;
}

/** A hold line that fits what the tool does, judged from its name. */
function lineForTool(name: string): string {
  const n = name.toLowerCase();
  if (/area|cover|address|postcode|zip/.test(n)) return 'Let me just check we cover that area.';
  if (/availab|slot|times|free/.test(n)) return "Let me see what we've got.";
  if (/book|reschedul|cancel|move|change/.test(n)) return 'Bear with me while I sort that out.';
  if (/appointment|booking/.test(n)) return 'Let me pull that up.';
  return 'One moment, let me check that for you.';
}

/**
 * What the caller hears while a tool runs, one line per wait: the first as the wait begins, then
 * shorter reassurance if it goes on.
 *
 * The first line comes from the tool's own `whileWaiting` text when that gives an example phrase
 * (the API writes them as "say something like 'let me have a look'"), so the wording stays the
 * platform's; otherwise it is chosen from the tool's name.
 */
export function holdLines(tool: { name: string; whileWaiting?: string | null }): string[] {
  return [
    quotedPhrase(tool.whileWaiting) ?? lineForTool(tool.name),
    "Thanks for bearing with me, it's just coming through.",
    'Sorry about the wait. Nearly there.',
  ];
}

/**
 * Said when the caller's request moves the call to another stage (from finding out what they need to
 * finding a time, say) and nothing has been said since they spoke. The next stage still has its answer
 * to work out, often a model call, a tool and a second model call, and the caller hears this meanwhile.
 * Kept short and neutral: it comes before whatever that stage says first, question or answer.
 */
export const HANDOFF_LINES = ['Sure, one moment.', 'Okay, one second.', 'Right, bear with me.'] as const;

/** The parts of a chat item this module reads. */
export interface SpokenItem {
  type: string;
  role?: string;
  textContent?: string;
  /** Unix milliseconds. */
  createdAt?: number;
}

/**
 * Whether the agent has already said something since the caller last spoke: the model often says
 * "let me check" itself before calling a tool, and a hold line straight after it would repeat it.
 */
export function agentSpokeSinceCaller(items: readonly SpokenItem[]): boolean {
  for (let i = items.length - 1; i >= 0; i--) {
    const item = items[i]!;
    if (item.type !== 'message' || !item.textContent?.trim()) continue;
    return item.role === 'assistant';
  }
  return false;
}

/**
 * Whether the caller has heard anything since they last spoke: the agent's own words, or a hold line
 * said after them. Hold lines stay out of the conversation, so when the last one was said (Unix
 * milliseconds, 0 for never) is passed in and compared with when the caller's last words came in.
 */
export function callerHeardSince(items: readonly SpokenItem[], heldAtMs: number): boolean {
  if (agentSpokeSinceCaller(items)) return true;
  for (let i = items.length - 1; i >= 0; i--) {
    const item = items[i]!;
    if (item.type === 'message' && item.role === 'user' && item.textContent?.trim())
      return heldAtMs > (item.createdAt ?? 0);
  }
  return heldAtMs > 0;
}
