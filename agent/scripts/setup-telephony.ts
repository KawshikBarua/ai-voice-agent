// Sets up LiveKit to take phone calls for the agent. One dispatch rule, listing the carrier trunks
// and LiveKit numbers it serves, puts each call in a room of its own with the agent, which then
// finds the tenant by the number dialled. Safe to run again: everything is found by name or number
// and updated in place.
//
//   node scripts/setup-telephony.ts --show               what is set up, and the numbers rented
//   node scripts/setup-telephony.ts --search [area code] LiveKit US numbers available to rent
//   node scripts/setup-telephony.ts --rent +1...         rent a LiveKit number and send it to the rule
//   node scripts/setup-telephony.ts --assign +1...       send an already rented number to the rule
//   node scripts/setup-telephony.ts +1... [+1...]        take numbers from a carrier's SIP trunk
//
// LiveKit's own numbers are US only, and cannot forward a call to a person yet. A carrier's number
// can: for Twilio, an Elastic SIP trunk whose Origination URI is this project's SIP URI (LiveKit
// Cloud → Settings → Project) with ;transport=tcp, with the number in your own Twilio account.

// From the server SDK, not @livekit/protocol: it carries its own copy of the protocol types.
import { AccessToken, RoomAgentDispatch, RoomConfiguration, SipClient } from 'livekit-server-sdk';

process.loadEnvFile(new URL('../.env.local', import.meta.url));

const TRUNK_NAME = 'frontly-inbound';
const RULE_NAME = 'frontly-receptionist';
const agentName = process.env.AGENT_NAME || 'frontly-receptionist';
const host = process.env.LIVEKIT_URL!.replace(/^ws/, 'http');

const sip = new SipClient(host, process.env.LIVEKIT_API_KEY, process.env.LIVEKIT_API_SECRET);

interface LiveKitNumber {
  id: string;
  e164Format?: string;
  e164_format?: string;
  status?: string;
  locality?: string;
  region?: string;
  sipDispatchRuleIds?: string[];
  sip_dispatch_rule_ids?: string[];
}
const e164 = (n: LiveKitNumber) => n.e164Format ?? n.e164_format ?? '?';
const rulesOf = (n: LiveKitNumber) => n.sipDispatchRuleIds ?? n.sip_dispatch_rule_ids ?? [];

/** LiveKit's Phone Numbers API, which the server SDK does not cover yet. */
async function phoneNumbers<T>(method: string, body: object): Promise<T> {
  const token = new AccessToken(process.env.LIVEKIT_API_KEY, process.env.LIVEKIT_API_SECRET, { ttl: '5m' });
  token.addSIPGrant({ admin: true });
  const response = await fetch(`${host}/twirp/livekit.PhoneNumberService/${method}`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${await token.toJwt()}`, 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
  const text = await response.text();
  if (!response.ok) throw new Error(`${method} failed: ${response.status} ${text}`);
  return JSON.parse(text) as T;
}

type Rule = Awaited<ReturnType<SipClient['listSipDispatchRule']>>[number];

/** Adds a carrier trunk's id, or a LiveKit number's, to what the rule serves. */
async function addToRule(rule: Rule, id: string) {
  if (rule.trunkIds.includes(id)) return;
  rule.trunkIds = [...rule.trunkIds, id];
  await sip.updateSipDispatchRule(rule.sipDispatchRuleId, rule);
}

/**
 * Sends a rented number to the dispatch rule, and only believes the number's own record afterwards.
 * LiveKit's dashboard links them by listing the number's id in the rule's trunk ids, so this does
 * the same: UpdatePhoneNumber refused the documented field with a bare 400 for every rule tried,
 * and answered 200 to the plural field without changing anything.
 */
async function assignRule(rule: Rule, phone_number: string) {
  const ruleId = rule.sipDispatchRuleId;
  const read = async () =>
    (await phoneNumbers<{ phone_number?: LiveKitNumber }>('GetPhoneNumber', { phone_number })).phone_number;

  const number = await read();
  if (!number) throw new Error(`${phone_number} is not rented on this project.`);
  if (rulesOf(number).includes(ruleId)) {
    console.log(`${phone_number} is already routed to dispatch rule ${ruleId}`);
    return;
  }
  await addToRule(rule, number.id);
  const saved = await read();
  if (!saved || !rulesOf(saved).includes(ruleId))
    throw new Error(`${phone_number} is NOT routed to the agent. In LiveKit Cloud → Telephony → Phone Numbers, ` +
      `open the number's ⋮ menu → Assign dispatch rule → ${RULE_NAME}.`);
  console.log(`${phone_number} is routed to dispatch rule ${ruleId}`);
}

/** The dispatch rule. Its trunk ids are left alone: they are what ties numbers to it. */
async function ensureRule() {
  let rule = (await sip.listSipDispatchRule()).find((r) => r.name === RULE_NAME);
  if (!rule) {
    rule = await sip.createSipDispatchRule({ type: 'individual', roomPrefix: 'call-' }, {
      name: RULE_NAME,
      roomConfig: new RoomConfiguration({ agents: [new RoomAgentDispatch({ agentName })] }),
    });
    console.log(`created dispatch rule ${rule.sipDispatchRuleId}`);
    return rule;
  }
  if (!rule.roomConfig?.agents.some((a) => a.agentName === agentName)) {
    rule.roomConfig = new RoomConfiguration({ agents: [new RoomAgentDispatch({ agentName })] });
    rule = await sip.updateSipDispatchRule(rule.sipDispatchRuleId, rule);
    console.log(`updated dispatch rule ${rule.sipDispatchRuleId}`);
  }
  return rule;
}

const args = process.argv.slice(2);
const flag = args[0]?.startsWith('--') ? args[0] : undefined;
const values = (flag ? args.slice(1) : args).map((a) => a.replace(/[\s()-]/g, ''));

if (flag === '--search') {
  const { items = [] } = await phoneNumbers<{ items?: LiveKitNumber[] }>('SearchPhoneNumbers', {
    country_code: 'US',
    ...(values[0] ? { area_code: values[0] } : {}),
    limit: 10,
  });
  for (const n of items) console.log(`${e164(n)}  ${[n.locality, n.region].filter(Boolean).join(', ')}`);
  if (!items.length) console.log('none available');
} else if (flag === '--show') {
  // Listed below.
} else {
  const bad = values.filter((n) => !/^\+[1-9]\d{6,14}$/.test(n));
  if (bad.length) throw new Error(`Not in international format (+15551234567): ${bad.join(', ')}`);
  if (!values.length) throw new Error('Give the phone numbers, or use --show or --search.');

  const rule = await ensureRule();

  if (flag === '--rent') {
    const { phone_numbers = [] } = await phoneNumbers<{ phone_numbers?: LiveKitNumber[] }>(
      'PurchasePhoneNumber', { phone_numbers: values });
    console.log(`rented ${phone_numbers.map(e164).join(', ') || values.join(', ')}`);
    for (const phone_number of values) await assignRule(rule, phone_number);
  } else if (flag === '--assign') {
    for (const phone_number of values) await assignRule(rule, phone_number);
  } else if (flag) {
    throw new Error(`Unknown option ${flag}.`);
  } else {
    let trunk = (await sip.listSipInboundTrunk()).find((t) => t.name === TRUNK_NAME);
    if (!trunk) {
      trunk = await sip.createSipInboundTrunk(TRUNK_NAME, values);
      console.log(`created inbound trunk ${trunk.sipTrunkId}`);
    } else {
      const missing = values.filter((n) => !trunk!.numbers.includes(n));
      if (missing.length) {
        trunk.numbers = [...trunk.numbers, ...missing];
        await sip.updateSipInboundTrunk(trunk.sipTrunkId, trunk);
        console.log(`added ${missing.join(', ')} to inbound trunk ${trunk.sipTrunkId}`);
      }
    }
    await addToRule(rule, trunk.sipTrunkId);
  }
}

if (flag !== '--search') {
  const trunk = (await sip.listSipInboundTrunk()).find((t) => t.name === TRUNK_NAME);
  const rule = (await sip.listSipDispatchRule()).find((r) => r.name === RULE_NAME);
  const { items: rented = [] } = await phoneNumbers<{ items?: LiveKitNumber[] }>('ListPhoneNumbers', { limit: 50 });
  console.log(trunk
    ? `carrier trunk ${trunk.sipTrunkId} (${trunk.name}): ${trunk.numbers.join(', ') || 'no numbers'}`
    : 'no carrier trunk');
  console.log(rule
    ? `dispatch rule ${rule.sipDispatchRuleId} (${rule.name}): trunks ${rule.trunkIds.join(', ') || 'any'}, ` +
      `rooms "${rule.rule?.rule.case === 'dispatchRuleIndividual' ? rule.rule.rule.value.roomPrefix : '?'}…", ` +
      `agent ${rule.roomConfig?.agents.map((a) => a.agentName).join(', ') || 'none'}`
    : 'no dispatch rule yet');
  console.log(rented.length
    ? `LiveKit numbers: ${rented.map((n) => `${e164(n)} (${n.status ?? '?'}, rule ${rulesOf(n).join(',') || 'none'})`).join('; ')}`
    : 'no LiveKit numbers rented');
}
