using AiReceptionist.Api.Common;

namespace AiReceptionist.Api.Services;

/// <summary>What happens when the model calls a tool.</summary>
public enum CallToolKind
{
    /// <summary>Answered by this API, at /api/v1/ai/tools/{orgId}/{name}.</summary>
    Custom,

    /// <summary>Hangs up once the caller has nothing more to ask.</summary>
    EndCall,

    /// <summary>Hands the caller to a person at <see cref="CallTool.TransferTo"/>.</summary>
    TransferCall,
}

/// <summary>
/// A tool the agent may call. <see cref="Parameters"/> is a JSON Schema object. <see cref="WhileWaiting"/>,
/// when set, says how the agent should fill the silence while the tool runs.
/// </summary>
public sealed record CallTool(CallToolKind Kind, string Name, string Description, object? Parameters = null,
    string? WhileWaiting = null, string? TransferTo = null);

/// <summary>A way out of a stage, and when the model should take it.</summary>
public sealed record CallEdge(string To, string When);

/// <summary>One stage of the call: its prompt, the only tools it offers beyond the general ones,
/// and the edges it may leave by.</summary>
public sealed record CallStage(string Name, string Prompt, IReadOnlyList<CallTool> Tools, IReadOnlyList<CallEdge> Edges);

/// <summary>The whole call: the tools every stage may use, and the stages, starting at triage.</summary>
public sealed record CallFlow(IReadOnlyList<CallTool> GeneralTools, IReadOnlyList<CallStage> Stages);

/// <summary>
/// The call as the agent runs it, whichever voice platform runs the agent: the tools every stage may
/// use, and the stages themselves — each with its own prompt, only the tools that stage of the call
/// needs, and the edges it may leave by. Fewer tools in front of the model on a turn means fewer wrong
/// calls and a faster reply.
///
/// Platform-neutral on purpose, so moving voice platform again means a new reader, not a new call flow.
/// and the LiveKit agent reads it from the voice agent config endpoint, so a change to a tool or a
/// stage reaches both from this one place.
///
/// Edges carry no parameters on purpose. A platform could substitute them into later state prompts
/// as dynamic variables, which puts words the caller chose into the instructions the agent
/// obeys. The conversation already holds the time they picked; nothing needs copying out of it.
/// </summary>
public static class CallFlowBuilder
{
    public static CallFlow Build(IndustryProfile profile, bool hasServiceArea, string? transferNumber, AgentPrompt prompt)
    {
        // On-site trades cannot dispatch without an address, so the agent must collect it. The phone is
        // not required: when the caller wants the number they are calling from, use_caller_number
        // stands in for it and the server reads the number off the call.
        string[] requiredBookingFields = profile.IsFieldService
            ? ["name", "service", "start_time", "service_address"]
            : ["name", "service", "start_time"];

        // whileWaiting makes the agent fill the silence while a tool runs. On a lookup that returns
        // instantly it produces a stock "one moment please" on every single turn, which is most of
        // what makes an agent sound like software — so it is opt-in per tool, and the filler is
        // phrased for that specific wait.
        CallTool Custom(string name, string description, object properties, string[] required,
            string? whileWaiting = null) =>
            new(CallToolKind.Custom, name, description, new { type = "object", properties, required }, whileWaiting);

        var str = (string desc) => new { type = "string", description = desc };

        // Never a number the model has to come up with: it cannot see the caller's, and asked for
        // "the one I'm calling from" it used to read out whatever number it could find.
        var useCallerNumber = str("'true' to use the number they are calling from; then leave phone out.");
        var phoneGiven = str("A different number they gave, if any.");

        var identifyCustomer = Custom("identify_customer",
            "Check whether the caller has been here before, by confirmed name and chosen number. Call it once while " +
            "taking booking details, or as soon as they say the job is where it was last time — it returns that address.",
            new { name = str("Full name, as confirmed"), use_caller_number = useCallerNumber, phone = phoneGiven },
            ["name"]);

        var checkAvailability = Custom("check_availability",
            "Open slots on ONE date. Call it once the caller has named a day, then keep the times for the rest of " +
            "the call. Call it again only for a different date, or to check a time they want that you were not given. " +
            "If they have named a time, send it: when it is taken the reply gives the nearest free ones. " +
            "It only offers times inside opening hours, on open days, with someone free to take them.",
            new
            {
                date = str("YYYY-MM-DD, or the caller's own words: 'today', 'tomorrow', 'friday'"),
                service = str("Service name, to size the slot"),
                time = str("A time they asked for, 24-hour, e.g. 12:30. Leave out if they named none."),
            },
            ["date"],
            whileWaiting: "Say something short and natural like 'let me have a look' — one short phrase only, never mention checking a system.");

        var bookAppointment = Custom("book_appointment",
            "Book the appointment, only after the caller has said yes to the day, time and service read back to them.",
            new
            {
                name = str("Full name, exactly as they confirmed it"),
                use_caller_number = useCallerNumber,
                phone = phoneGiven,
                service = str("Requested service name"),
                date = str("The day as the caller put it ('tomorrow', 'next Friday') or the date check_availability " +
                           "returned. Always send it — it decides the day."),
                start_time = str("The agreed local time, 24-hour, e.g. 14:30 — exactly the time the caller agreed, " +
                                 "with no timezone or 'Z'."),
                service_address = str("Full address of the job with any access details (flat, gate code). Required for on-site trades."),
                is_emergency = str("'true' if it is urgent"),
                notes = str("The problem, and anything else the visit needs"),
            },
            requiredBookingFields,
            whileWaiting: "Say something short like 'right, let me get that booked in' — one short phrase only.");

        var cancelAppointment = Custom("cancel_appointment",
            "Cancel their appointment once they confirm. Needs the name on it; if they have several, ask which.",
            new
            {
                use_caller_number = useCallerNumber,
                phone = phoneGiven,
                name = str("Full name on the booking"),
                date = str("Appointment date, only if they have several"),
                service = str("Service, only if they have several"),
            },
            ["name"]);

        var rescheduleAppointment = Custom("reschedule_appointment",
            "Move their appointment to a new agreed time. Needs the name on it.",
            new
            {
                use_caller_number = useCallerNumber,
                phone = phoneGiven,
                name = str("Full name on the booking"),
                new_date = str("The new day as the caller put it ('tomorrow', 'next Friday') or the date " +
                               "check_availability returned. Always send it — it decides the day."),
                new_time = str("The agreed new local time, 24-hour, e.g. 09:15 — no timezone or 'Z'."),
                date = str("CURRENT appointment date, only if they have several"),
                service = str("Service, only if they have several"),
            },
            ["name", "new_time"]);

        var checkAppointment = Custom("check_appointment",
            "Check the caller's next appointment, its status and payment status.",
            new
            {
                use_caller_number = useCallerNumber,
                phone = phoneGiven,
                name = str("Full name on the booking"),
                date = str("Appointment date, only if they have several"),
                service = str("Service, only if they have several"),
            },
            Array.Empty<string>());

        // Prices, services, hours, policies and FAQs, served from this platform's database when the
        // caller asks. Offered in every state, because "how much is that?" can come at any point —
        // and with no filler line: the lookup is a few milliseconds, so a "one moment" would be the
        // only pause in it.
        var lookupInfo = Custom("lookup_info",
            "Look up a fact about this business — a price, a service, opening hours or closures, a policy, an FAQ. " +
            "Call it when the caller asks something you have not already been told on this call. Never answer " +
            "one of these from memory.",
            new { question = str("What they want to know, in a few words. Use a name from your topic list where one fits.") },
            ["question"]);

        var generalTools = new List<CallTool>
        {
            lookupInfo,
            new(CallToolKind.EndCall, "end_call", "End the call politely once the caller has no further requests."),
        };

        // Strict E.164 (no spaces/dashes): a SIP transfer dials it as is.
        var transferE164 = PhoneUtil.Normalize(transferNumber);
        if (transferE164.Length > 0)
            generalTools.Add(new CallTool(CallToolKind.TransferCall, "transfer_to_human",
                "Transfer the caller to a human when they ask for a person or when you are uncertain how to help.",
                TransferTo: transferE164));

        // Finding a time is where an address is taken, so the area check lives there — offered only
        // to businesses that have drawn a coverage area, so nobody else's agent changes — along with
        // the customer lookup wherever "the same place as last time" can come up.
        var schedulingTools = new List<CallTool> { checkAvailability };
        if (hasServiceArea)
            schedulingTools.Add(Custom("check_service_area",
                "Check an address is real and inside the area this business covers, and say what to do next. Call it " +
                "as soon as the caller gives an address — even just a street and number, it searches this business's " +
                "own area first — and again only when they correct or add to it.",
                new { address = str("The address as the caller said it, however partial. Include the town only if they gave one.") },
                ["address"],
                whileWaiting: "Say something short and natural like 'let me just check we come out that way' — one short phrase only."));
        if (hasServiceArea || profile.IsFieldService)
            schedulingTools.Add(identifyCustomer);

        // A platform rejects a flow it cannot resolve with a flat error that names nothing. These two
        // say which edge or which stage is at fault, so a wrong name here is a line number rather than
        // an afternoon.
        CallEdge Edge(string to, string when) => AgentStates.All.Contains(to)
            ? new CallEdge(to, when)
            : throw new InvalidOperationException($"Call flow edge points at unknown stage '{to}'.");

        CallStage State(string name, CallTool[] stateTools, params CallEdge[] edges) => new(
            name,
            prompt.States.TryGetValue(name, out var statePrompt) ? statePrompt
                : throw new InvalidOperationException($"No prompt was built for call stage '{name}'."),
            stateTools,
            edges);

        var stages = new List<CallStage>
        {
            State(AgentStates.Triage, [],
                Edge(AgentStates.Scheduling, "The caller wants to book a new appointment or visit."),
                Edge(AgentStates.ExistingBooking,
                    "The caller wants to check, move or cancel an appointment they already have.")),

            State(AgentStates.Scheduling, schedulingTools.ToArray(),
                Edge(AgentStates.Booking, profile.IsFieldService
                    ? "The caller has agreed an arrival window from the ones check_availability returned, and the address is taken."
                    : "The caller has agreed a time from the ones check_availability returned."),
                Edge(AgentStates.ExistingBooking, "The caller actually means an appointment they already have.")),

            State(AgentStates.Booking, [identifyCustomer, bookAppointment],
                Edge(AgentStates.Scheduling,
                    "The caller wants a different day rather than any of the times offered, " +
                    "or, once this booking is done, they want another new one."),
                Edge(AgentStates.ExistingBooking,
                    "The caller wants to check, move or cancel an appointment they already have.")),

            State(AgentStates.ExistingBooking, [checkAppointment, rescheduleAppointment, cancelAppointment, checkAvailability],
                Edge(AgentStates.Scheduling, "The caller wants to book a new appointment as well.")),
        };

        return new CallFlow(generalTools, stages);
    }
}
