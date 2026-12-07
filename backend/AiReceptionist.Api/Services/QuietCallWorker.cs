using AiReceptionist.Api.Data.Repositories;

namespace AiReceptionist.Api.Services;

/// <summary>
/// Every minute, ends calls still marked in progress that have stopped reporting.
///
/// The voice agent reports a call every half minute while it lasts. Two minutes of nothing means the
/// call is over and neither the agent's final report nor LiveKit's webhook got here: the agent crashed,
/// its machine went to sleep, or the API was unreachable as the call ended. The call is ended at the
/// length last reported, at most half a minute short of the real one, so its minutes are billed rather
/// than lost and it stops showing as in progress. A final report that turns up later still corrects it.
/// </summary>
public class QuietCallWorker : BackgroundService
{
    /// <summary>How long a call may go unreported before it is ended: four missed half-minute reports.</summary>
    public static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(2);
    public const int BatchSize = 200;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<QuietCallWorker> _logger;

    public QuietCallWorker(IServiceScopeFactory scopes, ILogger<QuietCallWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await SweepAsync(stoppingToken);
    }

    /// <summary>One sweep. Returns how many calls it ended. Public so tests can run one without waiting.</summary>
    public async Task<int> SweepAsync(CancellationToken stoppingToken)
    {
        var ended = 0;
        try
        {
            using var scope = _scopes.CreateScope();
            var calls = scope.ServiceProvider.GetRequiredService<ICallRepository>();
            var recorder = scope.ServiceProvider.GetRequiredService<ICallRecorder>();

            foreach (var call in await calls.ListQuietCallsAsync(QuietFor, BatchSize))
            {
                if (stoppingToken.IsCancellationRequested) break;
                await recorder.EndQuietCallAsync(call.OrganizationId, call.ExternalCallId);
                ended++;
                _logger.LogWarning(
                    "Call {CallId} for org {OrgId} stopped reporting at {Seconds}s (last heard from {LastReported:u}) " +
                    "and no final report arrived; ended it at that length.",
                    call.ExternalCallId, call.OrganizationId, call.DurationSeconds, call.LastReportedAt);
            }
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // A failed sweep must not take the worker down; the next one is a minute away.
            _logger.LogWarning(ex, "Ending quiet calls failed after {Count}; it runs again in a minute.", ended);
        }
        return ended;
    }
}
