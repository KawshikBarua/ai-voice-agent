// Sets up LiveKit to take phone calls for the agent: one inbound SIP trunk that accepts calls to
// Frontly's numbers, and one dispatch rule that puts each call in a room of its own with the agent.
// The agent then finds the tenant by the number dialled, so adding a tenant's number is all that
// changes here. Safe to run again: the trunk and rule are found by name and updated in place.
//
//   node scripts/setup-telephony.ts +12176991707 [+1...]   add these numbers
//   node scripts/setup-telephony.ts --show                 print what is set up
//
// The carrier side is set up in the carrier's console: for Twilio, an Elastic SIP trunk whose
// Origination URI is this project's SIP URI (LiveKit Cloud → Settings → Project) with
// ;transport=tcp, and the numbers attached to that trunk.

// From the server SDK, not @livekit/protocol: it carries its own copy of the protocol types.
import { RoomAgentDispatch, RoomConfiguration, SipClient } from 'livekit-server-sdk';

process.loadEnvFile(new URL('../.env.local', import.meta.url));

const TRUNK_NAME = 'frontly-inbound';
const RULE_NAME = 'frontly-receptionist';
const agentName = process.env.AGENT_NAME || 'frontly-receptionist';

const sip = new SipClient(
  process.env.LIVEKIT_URL!.replace(/^ws/, 'http'),
  process.env.LIVEKIT_API_KEY,
  process.env.LIVEKIT_API_SECRET,
);

const args = process.argv.slice(2);
const show = args.includes('--show');
const numbers = args.filter((a) => a !== '--show').map((a) => a.replace(/[\s()-]/g, ''));
const bad = numbers.filter((n) => !/^\+[1-9]\d{6,14}$/.test(n));
if (bad.length) throw new Error(`Not in international format (+15551234567): ${bad.join(', ')}`);
if (!show && numbers.length === 0) throw new Error('Give the phone numbers to add, or --show.');

// ---- inbound trunk ----
let trunk = (await sip.listSipInboundTrunk()).find((t) => t.name === TRUNK_NAME);
if (!show) {
  if (!trunk) {
    trunk = await sip.createSipInboundTrunk(TRUNK_NAME, numbers);
    console.log(`created inbound trunk ${trunk.sipTrunkId}`);
  } else {
    const missing = numbers.filter((n) => !trunk!.numbers.includes(n));
    if (missing.length) {
      trunk.numbers = [...trunk.numbers, ...missing];
      trunk = await sip.updateSipInboundTrunk(trunk.sipTrunkId, trunk);
      console.log(`added ${missing.join(', ')} to inbound trunk ${trunk.sipTrunkId}`);
    }
  }
}

// ---- dispatch rule: a room per call, with the agent in it ----
let rule = (await sip.listSipDispatchRule()).find((r) => r.name === RULE_NAME);
if (!show && trunk) {
  if (!rule) {
    rule = await sip.createSipDispatchRule({ type: 'individual', roomPrefix: 'call-' }, {
      name: RULE_NAME,
      trunkIds: [trunk.sipTrunkId],
      roomConfig: new RoomConfiguration({ agents: [new RoomAgentDispatch({ agentName })] }),
    });
    console.log(`created dispatch rule ${rule.sipDispatchRuleId}`);
  } else {
    const dispatchesAgent = rule.roomConfig?.agents.some((a) => a.agentName === agentName) ?? false;
    if (!rule.trunkIds.includes(trunk.sipTrunkId) || !dispatchesAgent) {
      rule.trunkIds = [...new Set([...rule.trunkIds, trunk.sipTrunkId])];
      if (!dispatchesAgent)
        rule.roomConfig = new RoomConfiguration({ agents: [new RoomAgentDispatch({ agentName })] });
      rule = await sip.updateSipDispatchRule(rule.sipDispatchRuleId, rule);
      console.log(`updated dispatch rule ${rule.sipDispatchRuleId}`);
    }
  }
}

console.log(trunk
  ? `inbound trunk ${trunk.sipTrunkId} (${trunk.name}): ${trunk.numbers.join(', ') || 'no numbers'}`
  : 'no inbound trunk yet');
console.log(rule
  ? `dispatch rule ${rule.sipDispatchRuleId} (${rule.name}): trunks ${rule.trunkIds.join(', ') || 'any'}, ` +
    `rooms "${rule.rule?.rule.case === 'dispatchRuleIndividual' ? rule.rule.rule.value.roomPrefix : '?'}…", ` +
    `agent ${rule.roomConfig?.agents.map((a) => a.agentName).join(', ') || 'none'}`
  : 'no dispatch rule yet');
