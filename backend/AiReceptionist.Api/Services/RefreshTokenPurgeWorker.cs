using AiReceptionist.Api.Data.Repositories;

namespace AiReceptionist.Api.Services;

/// <summary>
/// Once a day, deletes refresh tokens that expired more than a month ago.
///
/// Every refresh stores a new token and keeps the old one, revoked, so that a replay of the old one
/// can be caught; a session that ends without signing out leaves its last token behind, never
/// revoked. Nothing removed either, so the table only grew. Once a token has expired it is refused
/// before anything else about it is looked at, so the API has no further use for it. The month's
/// grace keeps recent sessions on hand for looking into an incident.
/// </summary>
public class RefreshTokenPurgeWorker : BackgroundService
{
    public static readonly TimeSpan KeepAfterExpiry = TimeSpan.FromDays(30);
    public const int BatchSize = 5_000;
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<RefreshTokenPurgeWorker> _logger;

    public RefreshTokenPurgeWorker(IServiceScopeFactory scopes, ILogger<RefreshTokenPurgeWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first sweep waits a few minutes so it does not compete with start-up work.
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);

        using var timer = new PeriodicTimer(Interval);
        do
        {
            await PurgeAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One sweep, in batches so no single statement holds locks for long. Returns how many
    /// tokens were deleted. Public so tests can run a sweep without waiting.</summary>
    public async Task<int> PurgeAsync(CancellationToken stoppingToken)
    {
        var expiredBefore = DateTime.UtcNow - KeepAfterExpiry;
        var total = 0;
        try
        {
            using var scope = _scopes.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthRepository>();
            int deleted;
            do
            {
                deleted = await auth.DeleteExpiredRefreshTokensAsync(expiredBefore, BatchSize);
                total += deleted;
            } while (deleted == BatchSize && !stoppingToken.IsCancellationRequested);

            if (total > 0)
                _logger.LogInformation("Deleted {Count} refresh tokens that expired more than {Days} days ago.",
                    total, KeepAfterExpiry.TotalDays);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // A failed sweep must not take the worker down; tomorrow's tries again.
            _logger.LogWarning(ex, "Refresh token purge failed after deleting {Count}; it runs again tomorrow.", total);
        }
        return total;
    }
}
