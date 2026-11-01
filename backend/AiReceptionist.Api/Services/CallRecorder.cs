using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;

namespace AiReceptionist.Api.Services;

/// <summary>
/// Writes finished calls to CallLogs, which is what call history and billed minutes are read from.
/// The voice agent reports each call as it ends, and LiveKit's webhook reports the caller leaving;
/// either can arrive first, or be the only one that arrives, so each records the call or corrects
/// the record it finds.
/// </summary>
public interface ICallRecorder
{
    Task RecordAsync(int orgId, CallReading reading);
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
        var status = reading.Status ?? "Completed";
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

        // A call that connected and yet measures nothing is a report this platform could not read,
        // and it is billed as zero. Silence would make that indistinguishable from a caller who hung
        // up instantly, so it is said out loud — the alternative is minutes quietly given away.
        if (durationSec == 0 && status == "Completed")
            _logger.LogWarning("Call {CallId} for org {OrgId} completed but carried no usable duration. " +
                               "Recorded as zero minutes.", reading.CallId, orgId);

        if (customer is not null)
        {
            await _customers.AddTimelineEventAsync(new TimelineEvent
            {
                OrganizationId = orgId,
                CustomerId = customer.Id,
                EventType = "AiCall",
                Source = "AI",
                Notes = reading.Summary ?? $"Inbound call ({status.ToLowerInvariant()}), {durationSec}s",
            });
        }
    }

    private async Task CorrectAsync(int orgId, CallReading reading)
    {
        var correction = await _calls.ReconcileAsync(orgId, reading);
        if (correction is null) return;

        if (correction.DurationChanged)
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
    }
}
