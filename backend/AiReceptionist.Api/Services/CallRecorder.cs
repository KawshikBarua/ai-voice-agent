using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;

namespace AiReceptionist.Api.Services;

/// <summary>
/// Writes calls to CallLogs, which is what call history and billed minutes are read from.
///
/// The voice agent reports each call as it starts and every half minute while it lasts (in progress),
/// then once more as it ends; LiveKit's webhook reports the caller leaving; and
/// <see cref="QuietCallWorker"/> ends a call that has stopped reporting. Any of them can arrive first,
/// or be the only one that arrives, so each records the call or corrects the record it finds — and
/// whichever one ends the call does what is done once per call: matching the caller to a customer and
/// adding the call to that customer's timeline.
/// </summary>
public interface ICallRecorder
{
    Task RecordAsync(int orgId, CallReading reading);

    /// <summary>Ends a call still marked in progress at the length last reported, as Completed. Leaves
    /// alone a call that has ended since, and does nothing for one no longer on record.</summary>
    Task EndQuietCallAsync(int orgId, string callId);
}

public class CallRecorder : ICallRecorder
{
    private readonly ICallRepository _calls;
    private readonly ICustomerRepository _customers;
    private readonly ILogger<CallRecorder> _logger;

    public CallRecorder(ICallRepository calls, ICustomerRepository customers, ILogger<CallRecorder> logger)
    {
        _calls = calls;
        _customers = customers;
        _logger = logger;
    }

    public async Task RecordAsync(int orgId, CallReading reading)
    {
        if (reading.CallId is not null && await _calls.ExistsByCallIdAsync(orgId, reading.CallId))
        {
            await CorrectAsync(orgId, reading);
            return;
        }

        var from = reading.FromNumber.Length == 0 ? "unknown" : reading.FromNumber;
        var status = reading.InProgress ? CallStatus.InProgress : reading.Status ?? CallStatus.Completed;
        var durationSec = reading.DurationSeconds;

        // Returning-customer detection by phone (SRS §7)
        var customer = await _customers.FindReturningAsync(orgId, from, null, null);

        var callLogId = await _calls.CreateAsync(new CallLog
        {
            OrganizationId = orgId,
            CustomerId = customer?.Id,
            ExternalCallId = reading.CallId,
            FromNumber = from,
            Status = status,
            DurationSeconds = durationSec,
            Transcript = reading.Transcript,
            RecordingUrl = reading.RecordingUrl,
            Summary = reading.Summary,
            StartedAt = reading.StartedAtUtc,
        });

        // Lost the race to the other source recording this same call. The existence check above is a
        // read, so both can pass it; the unique index is what decides.
        if (callLogId == 0)
        {
            _logger.LogInformation("Call {CallId} was recorded concurrently; reconciling the existing record.",
                reading.CallId);
            await CorrectAsync(orgId, reading);
            return;
        }

        // On record from its first moment; the reading that ends it does the rest.
        if (reading.InProgress) return;

        await AfterCallEndedAsync(orgId, reading.CallId, callLogId, customer?.Id, matchCustomer: false, from,
            status, durationSec, reading.Summary);
    }

    // No status and no length: the reconcile files a call still in progress as Completed at the length
    // on record, and leaves one that has ended since exactly as it is.
    public Task EndQuietCallAsync(int orgId, string callId) =>
        CorrectAsync(orgId, new CallReading { CallId = callId });

    private async Task CorrectAsync(int orgId, CallReading reading)
    {
        var correction = await _calls.ReconcileAsync(orgId, reading);
        if (correction is null) return;

        // While a call runs its length grows with every report, and the report that ends it adds the
        // last few seconds: neither is news. A change to a call that had already ended is.
        if (correction.DurationChanged && correction.PreviousStatus != CallStatus.InProgress)
        {
            _logger.LogInformation("Call {CallId} for org {OrgId}: length corrected from {Before}s to {After}s.",
                reading.CallId, orgId, correction.PreviousSeconds, correction.CurrentSeconds);
        }
        else if (correction.LockedByInvoice && reading.DurationSeconds > 0
                 && reading.DurationSeconds != correction.CurrentSeconds)
        {
            _logger.LogWarning(
                "Call {CallId} for org {OrgId} was invoiced at {Recorded}s but was reported at {Actual}s. " +
                "The closed period ending {PeriodEnd:u} was left as issued; credit the difference by hand if needed.",
                reading.CallId, orgId, correction.CurrentSeconds, reading.DurationSeconds, correction.BilledPeriodEnd);
        }

        if (correction.Ended)
            await AfterCallEndedAsync(orgId, reading.CallId, correction.CallLogId, correction.CustomerId,
                matchCustomer: true, correction.FromNumber, correction.CurrentStatus, correction.CurrentSeconds,
                correction.Summary);
    }

    /// <summary>
    /// Done once per call, by whichever reading ends it. A call recorded as it started was matched to
    /// a customer then; a caller who was new at that point may have become one since — booking adds
    /// them — so with <paramref name="matchCustomer"/> the match is made again before the call goes on
    /// their timeline.
    /// </summary>
    private async Task AfterCallEndedAsync(int orgId, string? callId, int callLogId, int? customerId,
        bool matchCustomer, string from, string status, int durationSec, string? summary)
    {
        if (customerId is null && matchCustomer)
        {
            var customer = await _customers.FindReturningAsync(orgId, from, null, null);
            if (customer is not null && await _calls.LinkCustomerAsync(orgId, callLogId, customer.Id))
                customerId = customer.Id;
        }

        // A call that connected and yet measures nothing is a report this platform could not read,
        // and it is billed as zero. Silence would make that indistinguishable from a caller who hung
        // up instantly, so it is said out loud — the alternative is minutes quietly given away.
        if (durationSec == 0 && status == CallStatus.Completed)
            _logger.LogWarning("Call {CallId} for org {OrgId} completed but carried no usable duration. " +
                               "Recorded as zero minutes.", callId, orgId);

        if (customerId is not null)
        {
            await _customers.AddTimelineEventAsync(new TimelineEvent
            {
                OrganizationId = orgId,
                CustomerId = customerId.Value,
                EventType = "AiCall",
                Source = "AI",
                Notes = summary ?? $"Inbound call ({status.ToLowerInvariant()}), {durationSec}s",
            });
        }
    }
}
