using System.Text.Json;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.Api.Controllers;

/// <summary>
/// Custom-function endpoints invoked by the voice agent (the Node worker in /agent) DURING live calls
/// (SRS §15, §19). The JSON we return is read by the LLM and spoken to the caller. Authenticated by the
/// agent's X-Agent-Key.
/// All times spoken to callers are in the tenant's timezone; storage is UTC.
/// </summary>
[ApiController]
[Route("api/v1/ai/tools/{orgId:int}")]
[AllowAnonymous]
public class AiToolsController : ControllerBase
{
    private readonly IAiToolsRepository _ai;
    private readonly ICustomerRepository _customers;
    private readonly IAppointmentRepository _appointments;
    private readonly IEmployeeRepository _employees;
    private readonly INotificationService _notifications;
    private readonly ISettingsRepository _settings;
    private readonly IHolidayRepository _holidays;
    private readonly ICallEntitlementService _entitlement;
    private readonly IServiceAreaService _serviceArea;
    private readonly IKnowledgeLookupService _lookup;
    private readonly IConfiguration _config;
    private readonly ILogger<AiToolsController> _logger;

    public AiToolsController(IAiToolsRepository ai, ICustomerRepository customers,
        IAppointmentRepository appointments, IEmployeeRepository employees,
        INotificationService notifications, ISettingsRepository settings, IHolidayRepository holidays,
        ICallEntitlementService entitlement, IServiceAreaService serviceArea,
        IKnowledgeLookupService lookup, IConfiguration config, ILogger<AiToolsController> logger)
    {
        _config = config;
        _entitlement = entitlement;
        _serviceArea = serviceArea;
        _lookup = lookup;
        _ai = ai;
        _customers = customers;
        _appointments = appointments;
        _employees = employees;
        _notifications = notifications;
        _settings = settings;
        _holidays = holidays;
        _logger = logger;
    }

    // ---------- plumbing ----------

    /// <param name="CallerNumber">The caller ID the phone network delivered for this call, in E.164 —
    /// the one number on the call that did not come out of the model. Null on a web call or when
    /// the caller withheld it.</param>
    /// <param name="DialedNumber">The number they rang, which is this business's own.</param>
    private sealed record ToolContext(JsonElement Args, Organization Org, TimeZoneInfo Tz,
        string? CallerNumber, string? DialedNumber);

    private async Task<(ToolContext? ctx, IActionResult? error)> ReadAsync(int orgId)
    {
        // Fails closed: with no secret configured nobody gets in. These endpoints read customer records
        // and book or cancel appointments for whichever organization the URL names.
        if (!VoiceAgentKeyAttribute.Matches(_config, Request.Headers[VoiceAgentKeyAttribute.HeaderName].ToString()))
        {
            _logger.LogWarning("Rejected AI tool call for org {OrgId} on {Path}: agentKeyPresent={AgentKeyPresent}",
                orgId, Request.Path, Request.Headers.ContainsKey(VoiceAgentKeyAttribute.HeaderName));
            return (null, Unauthorized(new { result = "Unauthorized." }));
        }

        // Read only once the caller is known to be the agent.
        using var reader = new StreamReader(Request.Body);
        var raw = await reader.ReadToEndAsync();

        var org = await _settings.GetOrganizationAsync(orgId);
        if (org is null)
            return (null, NotFound(new { result = "Unknown organization." }));

        // An organization that is not entitled to be answered must not be able to book, cancel or
        // read customer data through its agent. That covers a suspended account and one the
        // operator has stopped by hand, one that is on no plan at all or has stopped paying, and one
        // whose free trial has run out — see ICallEntitlementService for why they are one decision.
        //
        // This is the second line, not the first: the agent reads the same decision as a call starts
        // and refuses it there. It stays because an account can stop being entitled mid-call, and a
        // call already in progress must still not be able to touch the data.
        //
        // The refusal is phrased for the agent to say out loud, because this reply is spoken to a
        // live caller — who is a member of the public and has no business hearing about a bill.
        var entitlement = await _entitlement.EvaluateAsync(orgId);
        if (!entitlement.IsAllowed)
        {
            _logger.LogWarning("Refused AI tool call for organization {OrgId} on {Path}: {Reason}.",
                orgId, Request.Path, entitlement.Explain());
            return (null, StatusCode(StatusCodes.Status403Forbidden,
                new { result = CallEntitlement.SpokenRefusal }));
        }

        var root = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw).RootElement;
        // The agent wraps parameters in "args"; accept a bare object too for manual testing.
        var args = root.TryGetProperty("args", out var a) ? a : root;

        // The agent sends the call itself beside the arguments. Its numbers are read here, on the
        // server, because the model has no way to know the caller's number — asked to use "the one
        // I'm calling from", it used to read out whatever number it could see in its prompt.
        // ToE164 leaves nothing but '+' and digits, so neither can carry anything else along.
        var call = root.TryGetProperty("call", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var caller = call.ValueKind == JsonValueKind.Object ? PhoneUtil.ToE164(Str(call, "from_number")) : null;
        var dialed = call.ValueKind == JsonValueKind.Object ? PhoneUtil.ToE164(Str(call, "to_number")) : null;

        return (new ToolContext(args, org, TenantTime.Resolve(org.Timezone), caller, dialed), null);
    }

    private static bool IsYes(string? value) =>
        value is not null && (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                              value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>The last four digits of a number, spaced for the agent to say one at a time.</summary>
    private static string Ending(string e164) => string.Join(" ", e164[^4..].ToCharArray());

    /// <summary>
    /// The number the caller wants to be reached on: the one they are calling from, read from the
    /// call rather than from the model, or one they gave. When there is none to use, the second
    /// value is what the agent should do about it.
    ///
    /// A number that belongs to this business — the one they dialled, its listed phone, its
    /// transfer line — is refused outright. None of those can be the caller's, and one of them
    /// standing in for it is exactly how a booking ended up filed under the transfer number and,
    /// from then on, under whoever had been booked against that number first.
    /// </summary>
    private async Task<(string? Phone, string? Problem)> ResolvePhoneAsync(ToolContext ctx)
    {
        string? phone;
        if (IsYes(Str(ctx.Args, "use_caller_number")))
        {
            if (ctx.CallerNumber is null)
                return (null, "The number they are calling from is not available on this call — it is withheld, " +
                              "or this is a web call. Say you can't see it and ask for the best number to reach them on.");
            phone = ctx.CallerNumber;
        }
        else
        {
            phone = Str(ctx.Args, "phone");
            if (PhoneUtil.Normalize(phone).TrimStart('+').Length < 7)
                return (null, "Ask whether to use the number they are calling from, or a different one. If they want " +
                              "the one they are calling from, send use_caller_number as 'true' and leave phone out.");
        }

        var agent = await _settings.GetAgentConfigAsync(ctx.Org.Id);
        if (SameNumber(phone, ctx.DialedNumber) || SameNumber(phone, ctx.Org.Phone) ||
            SameNumber(phone, agent?.TransferNumber) || SameNumber(phone, agent?.PhoneNumber))
            return (null, "That is this business's own number, not the caller's. Never use it for them. Ask whether to " +
                          "use the number they are calling from (send use_caller_number 'true'), or which number to use.");

        return (phone, null);
    }

    /// <summary>Two ways of writing one number, compared on the trailing digits so a missing
    /// country code on either side still matches.</summary>
    private static bool SameNumber(string? a, string? b)
    {
        var x = PhoneUtil.Normalize(a).TrimStart('+');
        var y = PhoneUtil.Normalize(b).TrimStart('+');
        if (x.Length < 7 || y.Length < 7) return false;
        var n = Math.Min(Math.Min(x.Length, y.Length), 10);
        return x[^n..] == y[^n..];
    }

    private static string? Str(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>Returns a reply for the agent to read, with the tenant's current local date and
    /// time attached to it. Dynamic variables are resolved once, when the call starts, and can be
    /// lost to a fault at the provider; this is our own channel and cannot be. Restating the clock on
    /// every tool reply re-anchors the agent several times a call, so a long conversation cannot
    /// drift back to the date the model assumes from its training data.</summary>
    private IActionResult Speak(object payload, ToolContext? ctx = null)
    {
        if (ctx is null) return Ok(payload);

        var body = JsonSerializer.SerializeToNode(payload)?.AsObject();
        if (body is null) return Ok(payload);

        body["current_datetime"] = $"{TenantTime.Describe(TenantTime.NowLocal(ctx.Tz))} ({ctx.Org.Timezone})";
        return Ok(body);
    }

    private static string SpokenTime(DateTime utc, TimeZoneInfo tz) =>
        TenantTime.ToLocal(utc, tz).ToString("dddd, MMMM d 'at' HH:mm");

    /// <summary>The bookable window for one local date: the weekday's business hours, unless the
    /// date is a marked closure, which shuts the day regardless of the weekly schedule. When there
    /// is no window the second value is the sentence for the agent to say — the caller hears a
    /// reason ("closed for Christmas Day") rather than a bare refusal.</summary>
    private async Task<(DayWindow? Window, string? Closed)> ResolveDayAsync(int orgId, Organization org, DateTime local)
    {
        if (await _holidays.FindAsync(orgId, local.Date) is { } holiday)
            return (null, $"The business is closed all day on {local:yyyy-MM-dd} for {holiday.Name}. " +
                          "Tell the caller and offer another day.");

        var window = BusinessHours.For(org.BusinessHoursJson, local.DayOfWeek);
        return window is null
            ? (null, $"The business is closed on {local:dddd}s. Offer another day.")
            : (window, null);
    }

    /// <summary>
    /// Announces something the AI did while nobody was watching, and never lets that get in the
    /// way of the call.
    ///
    /// The caller is on the phone at this point and the appointment is already committed. If the
    /// push service is unreachable, or notifications were never set up, the right outcome is a log
    /// line and a booking that still stands — not an apology to someone whose booking actually
    /// worked. The alert row is written first regardless, so the dashboard queue is complete even
    /// when delivery is not.
    /// </summary>
    private async Task AnnounceAsync(Alert alert)
    {
        try
        {
            await _notifications.RaiseAsync(alert);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not raise {Kind} alert for organization {OrgId}.",
                alert.Kind, alert.OrganizationId);
        }
    }

    /// <summary>Something happening today cannot wait for the next time somebody signs in, so it
    /// is chased like an emergency is. Anything further out is sent once and left alone.</summary>
    private static string SeverityFor(DateTime startLocal, DateTime nowLocal) =>
        startLocal.Date == nowLocal.Date ? AlertSeverity.Urgent : AlertSeverity.Info;

    /// <summary>
    /// Whether the name given on a call is the person a record belongs to: the first names agree,
    /// and so do the surnames when both have one. A shared word is not enough:
    /// "John Hunter" sharing a household number with "Lucy Hunter" is a different customer, and
    /// filing his booking under her is the mistake this exists to stop. Getting it wrong the other
    /// way costs a duplicate record somebody can merge; getting it wrong this way books a stranger.
    /// </summary>
    private static bool SamePerson(string? provided, string stored)
    {
        var a = NameTokens(provided);
        var b = NameTokens(stored);
        if (a.Length == 0 || b.Length == 0 || a[0] != b[0]) return false;
        return a.Length == 1 || b.Length == 1 || a[^1] == b[^1];

        static string[] NameTokens(string? name) => (name ?? "").ToLowerInvariant()
            .Split(new[] { ' ', '-', '.', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => new string(t.Where(char.IsLetter).ToArray()))
            .Where(t => t.Length > 0)
            .ToArray();
    }

    /// <summary>The record for this name under this number, or null when the number has nobody
    /// by that name — including when it has somebody else.</summary>
    private async Task<Customer?> FindCustomerAsync(int orgId, string phone, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : (await _customers.ListByPhoneAsync(orgId, phone)).FirstOrDefault(c => SamePerson(name, c.Name));

    /// <summary>A name and a phone number are things other people know. With this on (the default
    /// outside Development), appointment details are read or changed only for a caller whose
    /// caller ID is the number on the booking. Caller ID can be forged, so this raises the bar
    /// rather than proving identity.</summary>
    private bool CallerIdRequired =>
        _config.GetValue<bool?>("VoiceAgent:RequireCallerId")
        ?? !HttpContext.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment();

    private static bool OnOwnLine(ToolContext ctx, string phone) =>
        ctx.CallerNumber is not null && SameNumber(phone, ctx.CallerNumber);

    // ---------- tools ----------

    [HttpPost("identify_customer")]
    public async Task<IActionResult> IdentifyCustomer(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var (phone, problem) = await ResolvePhoneAsync(ctx);
        if (phone is null) return Speak(new { result = problem }, ctx);

        // Said back so the caller can hear it is the right number — the last four digits only.
        var numberNote = ctx.CallerNumber is not null && SameNumber(phone, ctx.CallerNumber)
            ? $" The number they are calling from ends {Ending(ctx.CallerNumber)}; confirm those four digits with them."
            : "";

        // A record is only ever matched on the number AND the name. Anyone can say a number, so a
        // number alone must never read somebody's name or address out to whoever is on the line —
        // and it must never let one person's booking be filed under another who shares it.
        var name = Str(ctx.Args, "name");
        if (string.IsNullOrWhiteSpace(name))
            return Speak(new { result = "Ask for their name first, then look them up with both." }, ctx);

        var customer = await FindCustomerAsync(orgId, phone, name);
        if (customer is null)
            return Speak(new
            {
                result = "No existing customer under that name and number — treat them as a new customer and " +
                         "never suggest anyone else is on file." + numberNote,
            }, ctx);

        // The address on file is what answers "same as last time" — the thing repeat customers
        // actually say instead of giving an address. Without it the agent has to make them read
        // out a street it already knows, which is the one part of the call they expected to skip.
        var mayReadAddress = !CallerIdRequired || OnOwnLine(ctx, phone);
        var onFile = mayReadAddress ? (customer.Address ?? "").Trim() : "";

        return Speak(new
        {
            result = $"Returning customer: {customer.Name}, {customer.TotalVisits} previous visits." +
                     (onFile.Length > 0
                         ? $" Last address on file: '{onFile}'. If they say 'same as last time' or similar, read " +
                           "this back to confirm it is still right and use it as the service address — do not make " +
                           "them dictate it again. If they name anywhere different, use what they say instead."
                         : " Ask for the address if the job needs it.") +
                     numberNote,
            customer = new { customer.Name, customer.TotalVisits, lastVisit = customer.LastVisit?.ToString("yyyy-MM-dd") },
            last_address = onFile.Length > 0 ? onFile : null,
        }, ctx);
    }

    [HttpPost("check_availability")]
    public async Task<IActionResult> CheckAvailability(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var nowLocal = TenantTime.NowLocal(ctx.Tz);
        if (ResolveRequestedDate(Str(ctx.Args, "date"), nowLocal) is not { } date)
            return Speak(new { result = "That is not a day I can read. Ask the caller which day suits them, then check that." }, ctx);

        if (date.Date < nowLocal.Date)
            return Speak(new
            {
                result = $"{date:dddd d MMMM yyyy} has already passed — today is {nowLocal:dddd d MMMM yyyy}. " +
                         "Ask the caller for a day that has not gone yet.",
            }, ctx);

        var (window, closed) = await ResolveDayAsync(orgId, ctx.Org, date);
        if (window is null) return Speak(new { result = closed }, ctx);

        var duration = 30;
        var urgent = false;
        if (Str(ctx.Args, "service") is { } serviceName &&
            await _ai.FindServiceByNameAsync(orgId, serviceName) is { } service)
        {
            duration = service.DurationMinutes;
            urgent = service.IsEmergency;
        }

        var wanted = TenantTime.ParseWallClock(Str(ctx.Args, "time")) is { } time
            ? date.Date + time.TimeOfDay
            : (DateTime?)null;
        var free = await FreeStartsAsync(orgId, ctx, date, window, duration, alsoTry: wanted);

        // The caller named a time: answer for that time, and if it is gone, with the nearest ones.
        if (wanted is { } requested)
        {
            return free.Contains(requested)
                ? Speak(new
                {
                    date = date.ToString("yyyy-MM-dd"),
                    result = $"{requested:HH:mm} on {date:dddd d MMMM yyyy} is free. When you book, " +
                             $"send date {date:yyyy-MM-dd}.",
                }, ctx)
                : await SuggestAsync(orgId, ctx, requested, wholeDay: false, duration, urgent);
        }

        // Nothing at all that day: go straight to the next day that has room.
        if (free.Count == 0)
            return await SuggestAsync(orgId, ctx, date.Date + window.Start, wholeDay: true, duration, urgent);

        var open = free.Select(s => s.ToString("HH:mm")).ToList();

        // The reply is read out by the agent, so it says the day the way a person would and tells it
        // what to do with the list. Handing over eight times with no instruction is what produces
        // the recital ("we have nine, nine thirty, ten, ten thirty…") that gives a bot away.
        return Speak(new
        {
            date = date.ToString("yyyy-MM-dd"),
            result = $"Free on {date:dddd d MMMM yyyy}: {string.Join(", ", open.Take(8))}. " +
                     "Offer two or three of these, not the whole list, and keep them for the rest " +
                     "of the call. If they want a time that is not listed, check this date again with " +
                     $"that time. When you book, send this date back as it is written here: {date:yyyy-MM-dd}.",
            slots = open,
        }, ctx);
    }

    /// <summary>The local start times still free on one date, for a job of this length.</summary>
    private async Task<List<DateTime>> FreeStartsAsync(int orgId, ToolContext ctx, DateTime date, DayWindow window,
        int minutes, int? excludeAppointmentId = null, DateTime? alsoTry = null)
    {
        var dayStartUtc = TenantTime.ToUtc(date.Date + window.Start, ctx.Tz);
        var dayEndUtc = TenantTime.ToUtc(date.Date + window.End, ctx.Tz);
        var taken = (await _ai.AppointmentsBetweenAsync(orgId, dayStartUtc, dayEndUtc))
            .Where(a => a.Id != excludeAppointmentId)
            .ToList();

        // How many appointments may run at once is a property of the slot, not of the business:
        // it is however many employees are on duty at that moment and not already with someone.
        // Organizations with no roster keep the single business-wide capacity.
        var roster = await _employees.LoadRosterAsync(orgId, date.Date, date.Date);
        var capacity = Math.Max(1, ctx.Org.MaxConcurrentAppointments);

        return SlotFinder.FreeStarts(date, window, minutes, roster, capacity, taken, ctx.Tz,
            TenantTime.NowLocal(ctx.Tz), alsoTry);
    }

    /// <summary>The reply for a time that cannot be had: the nearest free times that day, or else
    /// the first ones on the next day with room, looking up to a week ahead.</summary>
    /// <param name="excludeAppointmentId">The appointment being moved, which must not block itself.</param>
    private async Task<IActionResult> SuggestAsync(int orgId, ToolContext ctx, DateTime requested, bool wholeDay,
        int minutes, bool urgent, int? excludeAppointmentId = null)
    {
        var options = new List<DateTime>();
        // A whole day comes here only once it is known to be full, so the search starts the day after.
        for (var ahead = wholeDay ? 1 : 0; ahead <= 7 && options.Count == 0; ahead++)
        {
            var day = requested.Date.AddDays(ahead);
            var (window, _) = await ResolveDayAsync(orgId, ctx.Org, day);
            if (window is null) continue;

            // On a later day, aim for the same time of day, and offer exactly that if it is free.
            var sameTime = day + requested.TimeOfDay;
            var free = await FreeStartsAsync(orgId, ctx, day, window, minutes, excludeAppointmentId,
                alsoTry: wholeDay ? null : sameTime);
            options = wholeDay ? free.Take(2).ToList()
                : ahead > 0 && free.Contains(sameTime) ? [sameTime]
                : SlotFinder.Nearest(free, sameTime);
        }

        // Now and then, not every time, and never on an urgent job.
        var playful = !urgent && Random.Shared.Next(3) == 0;

        return Speak(new
        {
            date = options.Count > 0 ? options[0].ToString("yyyy-MM-dd") : null,
            result = BusySlotReply.For(requested, wholeDay, options, playful,
                excludeAppointmentId is null ? "date" : "new_date"),
            slots = options.Select(o => o.ToString("HH:mm")).ToList(),
        }, ctx);
    }

    /// <summary>
    /// The confirmed start of a booking, in the tenant's local time.
    ///
    /// The agent is dependable about the time of day — the caller says it out loud — and much less
    /// so about which date that time falls on, because it has to hold the day in its head across
    /// the conversation. So when the agent also passes the day in the caller's own words, that day
    /// wins and only the clock time is taken from <paramref name="startTime"/>. Booking then does
    /// no date arithmetic in the model at all: the same reader that answered check_availability
    /// decides the date, against this server's clock.
    /// </summary>
    private static DateTime? ResolveStartLocal(string? startTime, string? date, DateTime nowLocal)
    {
        // Read as written, never converted: see TenantTime.ParseWallClock for how a stray "Z"
        // used to move the booking by the server's own UTC offset.
        if (TenantTime.ParseWallClock(startTime) is not { } start)
            return null;

        return ResolveRequestedDate(date, nowLocal) is { } day
            ? day.Date + start.TimeOfDay
            : start;
    }

    /// <summary>
    /// Turns whatever the caller said into a local date: "2026-08-14", "tomorrow", "friday",
    /// "next tuesday".
    ///
    /// The agent's own clock cannot be relied on for this: the prompt is told the current time at
    /// the start of each call, but left to work out "tomorrow" from it, the model either dates it
    /// from its training data or checks several days until one lands — which is exactly the
    /// repeated-lookup behaviour that makes a call drag. Resolving the caller's own words here, in
    /// the tenant's timezone, keeps "can you do Friday?" to a single lookup and puts the date
    /// beyond the model's reach. Returns null when nothing usable was given.
    /// </summary>
    private static DateTime? ResolveRequestedDate(string? value, DateTime nowLocal)
    {
        var text = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text)) return null;

        var today = nowLocal.Date;

        // Anything with a digit is a real date the agent (or caller) spelled out. Words are handled
        // below: parsing them as dates is what turns "may" into the first of May.
        // Read as written, so a date-time with a "Z" on it cannot be converted onto the day before.
        if (text.Any(char.IsDigit))
            return TenantTime.ParseWallClock(value)?.Date;

        if (text.StartsWith("today") || text.StartsWith("tonight") || text.StartsWith("this ")) return today;
        if (text.StartsWith("tomorrow")) return today.AddDays(1);
        if (text.Contains("day after tomorrow")) return today.AddDays(2);

        // "next friday", "on friday", "coming friday" — the qualifier only matters when the caller
        // names the day it already is, where "next" is the one reading that clearly means a week out.
        var wantsNextWeek = text.StartsWith("next ");
        var word = text.Replace("next ", "").Replace("this ", "").Replace("coming ", "")
            .Replace("on ", "").Trim();

        var weekday = Enum.GetValues<DayOfWeek>()
            .Cast<DayOfWeek?>()
            .FirstOrDefault(d => word.StartsWith(d!.Value.ToString().ToLowerInvariant()[..3]));
        if (weekday is null) return null;

        var ahead = ((int)weekday.Value - (int)today.DayOfWeek + 7) % 7;
        if (ahead == 0 && wantsNextWeek) ahead = 7;
        return today.AddDays(ahead);
    }

    /// <summary>
    /// Holds the address a caller has just given up against the branches' coverage areas, before
    /// anyone spends the rest of the call arranging a visit to it.
    ///
    /// The reply is written for the agent to act on, not to read out word for word: it says what
    /// was found and what to do about it. Where a landmark came back it is included, because
    /// "just by the Natural History Museum?" catches a wrong street far more reliably than
    /// reading a postcode back does.
    ///
    /// This is a courtesy to the conversation, not the enforcement — book_appointment runs the
    /// same check itself, so skipping this tool cannot get an out-of-area job booked.
    /// </summary>
    [HttpPost("check_service_area")]
    public async Task<IActionResult> CheckServiceArea(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var address = Str(ctx.Args, "address");
        if (string.IsNullOrWhiteSpace(address))
            return Speak(new { result = "Ask where the work is — a street and number is enough to start with, and " +
                                        "this will work out the town. Never ask for a postcode or ZIP." }, ctx);

        var area = await _serviceArea.EvaluateAsync(orgId, address, HttpContext.RequestAborted);
        return Speak(AreaReply(area), ctx);
    }


    /// <summary>A distance the agent can read out without tripping over "1 miles".</summary>
    private static string Miles(double? miles) =>
        $"{miles:0} mile{(Math.Round(miles ?? 0) == 1 ? "" : "s")}";

    /// <summary>The agent's side of a coverage verdict: what happened, and what to do next. Shared
    /// by check_service_area and book_appointment so the caller cannot be told one thing when the
    /// address is checked and something else when it is booked.</summary>
    private static object AreaReply(ServiceAreaResult area) => new
    {
        result = area.Status switch
        {
            ServiceAreaStatus.Covered =>
                $"'{area.Place!.DisplayName}' is inside the area covered from {area.Branch!.Name}" +
                (area.NearestLandmark is { } near ? $", near {near}" : "") +
                ". Confirm the address back to the caller in their own words and carry on with the booking." +
                PrecisionNote(area),

            ServiceAreaStatus.OutOfRange =>
                // Not "in <city>": a verdict reached on how far a street or town reaches is not in
                // any city a branch covers, and the map does not always name one anyway.
                $"'{area.Place!.DisplayName}' is near the area {area.Branch!.Name} covers, but about " +
                $"{Miles(area.DistanceMiles)} from its centre — beyond the {Miles(area.Branch.CoverageRadiusMiles)} it normally " +
                "travels. Take the booking anyway, and tell them plainly that it is outside the usual area so a " +
                "colleague will ring back to confirm it. Do not promise it is definitely going ahead." +
                PrecisionNote(area),

            ServiceAreaStatus.Outside =>
                $"'{area.Place!.DisplayName}' is not in any area this business covers — the nearest branch is " +
                $"{area.Branch?.Name} in {area.Branch?.PlaceName}, about {Miles(area.DistanceMiles)} away. Check you have " +
                "the right town in case you misheard. If it is right, apologise, say plainly that it is outside " +
                "the area served, and suggest they find someone local. Do not book anything.",

            ServiceAreaStatus.Ambiguous =>
                $"That street exists in more than one place this business covers: {string.Join(", ", area.CandidateTowns)}. " +
                "Ask which of those towns they are in — just the town, nothing else — and check again with it added. " +
                "Do not guess, and do not tell them the address was not found: it was, more than once.",

            ServiceAreaStatus.NotFound =>
                "Neither that address nor the area it is in could be found on the map. Read back what you heard and " +
                "ask them to confirm the street, the number and the town, then check again. If it still cannot be " +
                "found, book it anyway: it will be flagged for a colleague to confirm the address before anyone " +
                "travels, so tell the caller someone will ring to confirm it. Never ask for a postcode or ZIP.",

            // Nothing to check against, or nothing to check with. Either way the call carries on
            // exactly as it did before coverage areas existed.
            _ => "No coverage check applies. Carry on with the booking.",
        },
        // "Covered" as the agent has always read it: found, and somewhere this business goes. An
        // unfound address can be booked, but it is not covered.
        covered = area.Bookable && area.Status != ServiceAreaStatus.NotFound,
        needs_confirmation = area.NeedsConfirmation,
        resolved_address = area.Place?.DisplayName,
        landmark = area.NearestLandmark,
    };

    /// <summary>What the agent needs to know when the map placed the address only roughly; nothing
    /// for an exact match.</summary>
    private static string PrecisionNote(ServiceAreaResult area) => area.Precision switch
    {
        GeoPrecision.Street =>
            " The map has the street but not that house number, which is common and no reason to doubt it. " +
            "Read the number back once to be sure you heard it right.",
        GeoPrecision.Area =>
            " The exact address is not on the map, so this was judged on the area they gave, which is enough to " +
            "book on. If they have not given a street and number yet, ask for them so the technician can find the place.",
        _ => "",
    };

    [HttpPost("book_appointment")]
    public async Task<IActionResult> BookAppointment(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var nowLocal = TenantTime.NowLocal(ctx.Tz);
        var name = Str(ctx.Args, "name")?.Trim();
        var serviceName = Str(ctx.Args, "service");
        if (string.IsNullOrWhiteSpace(name) || serviceName is null ||
            ResolveStartLocal(Str(ctx.Args, "start_time"), Str(ctx.Args, "date"), nowLocal) is not { } startLocal)
            return Speak(new { result = "Missing details — ask for their name, the service and a confirmed start time." }, ctx);

        var (phone, phoneProblem) = await ResolvePhoneAsync(ctx);
        if (phone is null) return Speak(new { result = phoneProblem }, ctx);

        if (startLocal <= nowLocal)
            return Speak(new
            {
                result = $"{startLocal:dddd d MMMM yyyy} at {startLocal:HH:mm} has already passed — it is now " +
                         $"{TenantTime.Describe(nowLocal)}. Ask for a day and time still to come.",
            }, ctx);

        // Field-service trades dispatch a technician — a job address is mandatory.
        var profile = IndustryTemplates.Resolve(ctx.Org.Industry);
        var serviceAddress = Str(ctx.Args, "service_address");
        if (profile.IsFieldService && string.IsNullOrWhiteSpace(serviceAddress))
            return Speak(new
            {
                result = "A service address is required before booking. Ask where the work is — a street and number " +
                         "is enough, and the coverage check will work out the town. Never ask for a postcode or ZIP. " +
                         "Include any access detail they have already mentioned (flat or suite number, gate code, " +
                         "which door to use) in the address you send.",
            }, ctx);


        // The same check check_service_area does, run again here because this is the point that
        // actually costs money. The agent is asked to check the address when it is given, but a
        // model that skips a tool must not be able to book a job nobody can reach — and the
        // lookup was cached moments ago, so re-running it adds nothing to the call.
        var area = await _serviceArea.EvaluateAsync(orgId, serviceAddress, HttpContext.RequestAborted);
        if (!area.Bookable) return Speak(AreaReply(area), ctx);

        var (window, closed) = await ResolveDayAsync(orgId, ctx.Org, startLocal);
        if (window is null) return Speak(new { result = closed }, ctx);

        var service = await _ai.FindServiceByNameAsync(orgId, serviceName);
        if (service is null)
            return Speak(new { result = $"No service matching '{serviceName}' was found. Ask which listed service they want." }, ctx);

        var urgent = service.IsEmergency ||
                     string.Equals(Str(ctx.Args, "is_emergency"), "true", StringComparison.OrdinalIgnoreCase);
        if (startLocal.TimeOfDay < window.Start || startLocal.TimeOfDay + TimeSpan.FromMinutes(service.DurationMinutes) > window.End)
            return await SuggestAsync(orgId, ctx, startLocal, wholeDay: false, service.DurationMinutes, urgent);

        var startUtc = TenantTime.ToUtc(startLocal, ctx.Tz);
        var endUtc = startUtc.AddMinutes(service.DurationMinutes);

        // Who could take this slot. The database picks which of them actually does, in the same
        // transaction as the insert, so two calls landing on the last free person cannot both win.
        var roster = await _employees.LoadRosterAsync(orgId, startLocal.Date, startLocal.Date);
        SlotAssignment? assignment = null;
        if (roster.Enabled)
        {
            var onDuty = roster.OnDuty(startLocal, startLocal.AddMinutes(service.DurationMinutes));
            if (onDuty.Count == 0)
                return await SuggestAsync(orgId, ctx, startLocal, wholeDay: false, service.DurationMinutes, urgent);
            assignment = SlotAssignment.Any(onDuty.Select(e => e.Id));
        }

        // The booking goes to the person who gave their name. A number already on file under
        // someone else is a shared phone, not a returning customer, so they get their own record
        // rather than being booked in as the other person.
        var customer = await FindCustomerAsync(orgId, phone, name);
        var customerId = customer?.Id ?? await _customers.CreateAsync(new Customer
        {
            OrganizationId = orgId, Name = name, Phone = phone,
        });

        // Atomic capacity-checked insert — safe against concurrent calls booking the same slot.
        var appointment = new Appointment
        {
            OrganizationId = orgId,
            CustomerId = customerId,
            ServiceId = service.Id,
            StartAt = startUtc,
            EndAt = endUtc,
            Status = AppointmentStatus.Scheduled,
            PaymentStatus = "Unpaid",
            Amount = service.MinPrice,
            ServiceAddress = string.IsNullOrWhiteSpace(serviceAddress) ? null : serviceAddress,
            // What the caller said stays in ServiceAddress; what the map made of it is kept
            // beside it rather than over it, so the words they used are never lost.
            AreaStatus = area.StoredStatus,
            ServiceLocationJson = area.ToJson(),
            IsEmergency = urgent,
            Notes = Str(ctx.Args, "notes") is { } n ? $"[AI] {n}" : "[AI] Booked during phone call",
        };
        var appointmentId = await _appointments.TryCreateAsync(appointment, assignment);
        if (appointmentId is null)
            return await SuggestAsync(orgId, ctx, startLocal, wholeDay: false, service.DurationMinutes, urgent);

        // TryCreateAsync writes back whoever it settled on, so the caller is told who they are
        // seeing rather than just that they are in the diary.
        var assignedTo = roster.Employees.FirstOrDefault(e => e.Id == appointment.EmployeeId)?.Name;

        await _customers.AddTimelineEventAsync(new TimelineEvent
        {
            OrganizationId = orgId, CustomerId = customerId,
            EventType = "AppointmentBooked", Source = "AI",
            Notes = $"{service.Name} on {startLocal:yyyy-MM-dd HH:mm}",
        });

        // Nobody is watching the dashboard at 2am. This is the moment the business finds out.
        appointment.Id = appointmentId.Value;
        await AnnounceAsync(NotificationService.ForBooking(
            orgId, appointment, ctx.Org, service.Name, name, startLocal, nowLocal, assignedTo));

        return Speak(new
        {
            result = $"Booked: {service.Name} on {SpokenTime(startUtc, ctx.Tz)} for {name}, " +
                     $"on the number ending {Ending(PhoneUtil.Normalize(phone))}." +
                     (assignedTo is null ? "" : $" {assignedTo} will be looking after them.") +
                     (string.IsNullOrWhiteSpace(serviceAddress) ? "" : $" Technician will attend {serviceAddress}.") +
                     $" Confirmation number {appointmentId}." +
                     // Said last so it is the part the caller is left with. The booking is
                     // real either way; what is not settled is whether anyone can get there.
                     area.Status switch
                     {
                         ServiceAreaStatus.OutOfRange =>
                             " That address is outside the area normally covered, so tell them the booking is " +
                             "down but a colleague will ring back to confirm it — do not say it is guaranteed.",
                         ServiceAreaStatus.NotFound =>
                             " The address could not be found on the map, so tell them the booking is down and a " +
                             "colleague will ring to confirm the address before the visit.",
                         _ => "",
                     },
            appointmentId,
            staff = assignedTo,
            needs_confirmation = area.NeedsConfirmation,
        }, ctx);
    }

    [HttpPost("cancel_appointment")]
    public async Task<IActionResult> CancelAppointment(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var (appt, message) = await FindCallerAppointmentAsync(orgId, ctx, requireName: true);
        if (appt is null) return Speak(new { result = message }, ctx);

        await _appointments.UpdateStatusAsync(orgId, appt.Id, AppointmentStatus.Cancelled);
        await _customers.AddTimelineEventAsync(new TimelineEvent
        {
            OrganizationId = orgId, CustomerId = appt.CustomerId,
            EventType = "AppointmentCancelled", Source = "AI",
            Notes = $"{appt.ServiceName} on {SpokenTime(appt.StartAt, ctx.Tz)}",
        });

        // A cancellation for later today matters as much as a booking for later today: there is a
        // gap in the diary now, and somebody may be about to travel to it.
        var cancelledLocal = TenantTime.ToLocal(appt.StartAt, ctx.Tz);
        await AnnounceAsync(new Alert
        {
            OrganizationId = orgId,
            Kind = AlertKind.AppointmentCancelled,
            Severity = SeverityFor(cancelledLocal, TenantTime.NowLocal(ctx.Tz)),
            Title = $"Cancelled — {cancelledLocal:ddd d MMM} at {cancelledLocal:HH:mm}",
            Body = $"{appt.CustomerName ?? "A caller"} cancelled {appt.ServiceName}.",
            Url = "/appointments",
            AppointmentId = appt.Id,
        });

        return Speak(new { result = $"Cancelled the {appt.ServiceName} appointment on {SpokenTime(appt.StartAt, ctx.Tz)}." }, ctx);
    }

    [HttpPost("reschedule_appointment")]
    public async Task<IActionResult> RescheduleAppointment(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var nowLocal = TenantTime.NowLocal(ctx.Tz);
        if (ResolveStartLocal(Str(ctx.Args, "new_time"), Str(ctx.Args, "new_date"), nowLocal) is not { } newLocal)
            return Speak(new { result = "Ask for the new date and time before rescheduling." }, ctx);
        if (newLocal <= nowLocal)
            return Speak(new
            {
                result = $"{newLocal:dddd d MMMM yyyy} at {newLocal:HH:mm} has already passed — it is now " +
                         $"{TenantTime.Describe(nowLocal)}. Ask for a day and time still to come.",
            }, ctx);

        var (window, closed) = await ResolveDayAsync(orgId, ctx.Org, newLocal);
        if (window is null) return Speak(new { result = closed }, ctx);

        var (appt, message) = await FindCallerAppointmentAsync(orgId, ctx, requireName: true);
        if (appt is null) return Speak(new { result = message }, ctx);

        var newStartUtc = TenantTime.ToUtc(newLocal, ctx.Tz);
        var newEndUtc = newStartUtc + (appt.EndAt - appt.StartAt);

        // Whoever has the appointment keeps it if they are working the new time and free then;
        // otherwise it moves to someone who is. Being moved to a different day should not have to
        // mean being moved to a different person.
        var minutes = (int)(appt.EndAt - appt.StartAt).TotalMinutes;
        if (newLocal.TimeOfDay < window.Start || newLocal.TimeOfDay + TimeSpan.FromMinutes(minutes) > window.End)
            return await SuggestAsync(orgId, ctx, newLocal, wholeDay: false, minutes, appt.IsEmergency, appt.Id);

        var roster = await _employees.LoadRosterAsync(orgId, newLocal.Date, newLocal.Date);
        SlotAssignment? assignment = null;
        if (roster.Enabled)
        {
            var onDuty = roster.OnDuty(newLocal, newLocal + (appt.EndAt - appt.StartAt));
            if (onDuty.Count == 0)
                return await SuggestAsync(orgId, ctx, newLocal, wholeDay: false, minutes, appt.IsEmergency, appt.Id);
            assignment = SlotAssignment.Any(onDuty.Select(e => e.Id)).Preferring(appt.EmployeeId);
        }

        if (!await _appointments.TryRescheduleAsync(orgId, appt.Id, newStartUtc, newEndUtc, assignment))
            return await SuggestAsync(orgId, ctx, newLocal, wholeDay: false, minutes, appt.IsEmergency, appt.Id);

        await _customers.AddTimelineEventAsync(new TimelineEvent
        {
            OrganizationId = orgId, CustomerId = appt.CustomerId,
            EventType = "AppointmentRescheduled", Source = "AI",
            Notes = $"Moved to {newLocal:yyyy-MM-dd HH:mm}",
        });

        // Urgent if either end of the move is today — the old slot has just emptied, or the new
        // one is about to be needed.
        var movedFromLocal = TenantTime.ToLocal(appt.StartAt, ctx.Tz);
        var today = TenantTime.NowLocal(ctx.Tz);
        await AnnounceAsync(new Alert
        {
            OrganizationId = orgId,
            Kind = AlertKind.AppointmentRescheduled,
            Severity = SeverityFor(newLocal, today) == AlertSeverity.Urgent || SeverityFor(movedFromLocal, today) == AlertSeverity.Urgent
                ? AlertSeverity.Urgent
                : AlertSeverity.Info,
            Title = $"Moved to {newLocal:ddd d MMM} at {newLocal:HH:mm}",
            Body = $"{appt.CustomerName ?? "A caller"} moved {appt.ServiceName} from " +
                   $"{movedFromLocal:ddd d MMM} at {movedFromLocal:HH:mm}.",
            Url = "/appointments",
            AppointmentId = appt.Id,
        });

        return Speak(new { result = $"Rescheduled to {SpokenTime(newStartUtc, ctx.Tz)}." }, ctx);
    }

    [HttpPost("check_appointment")]
    public async Task<IActionResult> CheckAppointment(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var (appt, message) = await FindCallerAppointmentAsync(orgId, ctx, requireName: false);
        if (appt is null) return Speak(new { result = message }, ctx);

        return Speak(new
        {
            result = $"Next appointment: {appt.ServiceName} on {SpokenTime(appt.StartAt, ctx.Tz)}. " +
                     $"Status: {appt.Status}. Payment: {appt.PaymentStatus}.",
        }, ctx);
    }

    /// <summary>
    /// A fact about the business — a price, a service, the hours, a policy, an FAQ — looked up the
    /// moment a caller asks for it, from the same rows the dashboard edits.
    ///
    /// This is what stands in for a provider's knowledge base: the prompt carries only a short index of
    /// what is on file, and the detail arrives when it is wanted, two or three entries at a time.
    /// The question is only ever compared against this tenant's own entries in memory — it is not
    /// part of any query — and nothing about any customer is in what it can return.
    /// </summary>
    [HttpPost("lookup_info")]
    public async Task<IActionResult> LookupInfo(int orgId)
    {
        var (ctx, error) = await ReadAsync(orgId);
        if (ctx is null) return error!;

        var question = Str(ctx.Args, "question")?.Trim();
        if (string.IsNullOrEmpty(question))
            return Speak(new { result = "Say what the caller wants to know, in a few words." }, ctx);
        if (question.Length > 300) question = question[..300];

        var matches = await _lookup.SearchAsync(orgId, question);
        if (matches.Count == 0)
            return Speak(new
            {
                result = "Nothing on file answers that. Do not guess: say you will get it checked and have someone " +
                         "call them back, or offer to put them through to a colleague.",
            }, ctx);

        return Speak(new
        {
            result = "From the business's own records. Answer from this in your own words — never read it out " +
                     "word for word, and never add to it:\n" + string.Join("\n", matches.Select(m => "- " + m.Text)),
        }, ctx);
    }

    /// <summary>Resolves which appointment the caller means. Requires phone; optionally
    /// verifies the caller's name (cancel/reschedule); disambiguates by date and/or
    /// service, and lists the options when several appointments match.</summary>
    private async Task<(Appointment? appt, string message)> FindCallerAppointmentAsync(
        int orgId, ToolContext ctx, bool requireName)
    {
        var (phone, problem) = await ResolvePhoneAsync(ctx);
        if (phone is null)
            return (null, problem!);

        if (CallerIdRequired && !OnOwnLine(ctx, phone))
            return (null, "Appointment details can only be given or changed on a call from the phone number " +
                          "on the booking. Tell the caller, and offer to transfer them to a person.");

        var onNumber = await _customers.ListByPhoneAsync(orgId, phone);
        if (onNumber.Count == 0)
            return (null, "No customer found with that phone number.");

        // Several people can share a number, so the name decides whose appointment this is. Only a
        // look-up on the caller's own line, with one person on it, may go ahead without one: anyone
        // can say somebody else's number, and a change never goes ahead on a number alone.
        var name = Str(ctx.Args, "name");
        var ownLine = OnOwnLine(ctx, phone);
        var customer = onNumber.Count == 1 && !requireName && ownLine
            ? onNumber[0]
            : onNumber.FirstOrDefault(c => SamePerson(name, c.Name));
        if (customer is null)
            return (null, "The name does not match this phone number's record. Ask the caller to confirm " +
                          "the full name on the appointment; if it still does not match, transfer to a human.");

        DateTime? fromUtc = null, toUtc = null;
        if (ResolveRequestedDate(Str(ctx.Args, "date"), TenantTime.NowLocal(ctx.Tz)) is { } d)
        {
            fromUtc = TenantTime.ToUtc(d.Date, ctx.Tz);
            toUtc = TenantTime.ToUtc(d.Date.AddDays(1), ctx.Tz);
        }

        var matches = (await _ai.UpcomingAppointmentsAsync(orgId, customer.Id,
            fromUtc, toUtc, Str(ctx.Args, "service"))).ToList();

        return matches.Count switch
        {
            0 => (null, $"{customer.Name} has no matching upcoming appointments."),
            1 => (matches[0], ""),
            _ => (null, "Multiple appointments found — ask which one they mean: " +
                        string.Join("; ", matches.Select(m => $"{m.ServiceName} on {SpokenTime(m.StartAt, ctx.Tz)}"))),
        };
    }
}
