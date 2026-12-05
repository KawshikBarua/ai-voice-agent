using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories.Interface;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services.Interface;
using Microsoft.Extensions.Options;

namespace AiReceptionist.Api.Services;

/// <summary>
/// Moves request log entries from the queue to the database in batches, and deletes entries past the
/// retention period once an hour.
///
/// A failed write is reported and the batch is dropped rather than retried forever: the log must never
/// hold up the API, and a database that is down is better reported once than retried in a loop.
/// </summary>
public class RequestLogWriter : BackgroundService
{
    private const int BatchSize = 200;
    private const int DeleteBatchSize = 5_000;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);

    private readonly IRequestLogQueue _queue;
    private readonly IRequestLogRepository _repository;
    private readonly RequestLoggingOptions _options;
    private readonly ILogger<RequestLogWriter> _logger;

    public RequestLogWriter(IRequestLogQueue queue, IRequestLogRepository repository,
        IOptions<RequestLoggingOptions> options, ILogger<RequestLogWriter> logger)
    {
        _queue = queue;
        _repository = repository;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first cleanup waits a few minutes so it does not compete with startup work.
        var nextCleanup = DateTime.UtcNow.AddMinutes(5);
        var batch = new List<ApiRequestLog>(BatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Wake for new entries, or at least every 30 seconds so the cleanup still runs on a quiet server.
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                wait.CancelAfter(TimeSpan.FromSeconds(30));
                await _queue.Reader.WaitToReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // The 30-second timer, not shutdown.
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await DrainAsync(batch);
            ReportDrops();

            if (DateTime.UtcNow >= nextCleanup)
            {
                await CleanupAsync(stoppingToken);
                nextCleanup = DateTime.UtcNow.Add(CleanupInterval);
            }
        }

        // Shutting down: write what is already queued so the last requests are not lost.
        await DrainAsync(batch);
        ReportDrops();
    }

    /// <summary>Writes everything currently queued. Public so tests can flush without waiting.</summary>
    public async Task DrainAsync(List<ApiRequestLog> batch)
    {
        while (_queue.Reader.TryRead(out var entry))
        {
            batch.Add(entry);
            if (batch.Count >= BatchSize) await WriteAsync(batch);
        }
        if (batch.Count > 0) await WriteAsync(batch);
    }

    private async Task WriteAsync(List<ApiRequestLog> batch)
    {
        try
        {
            await _repository.InsertAsync(batch);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write {Count} request log entries; they were dropped.", batch.Count);
        }
        finally
        {
            batch.Clear();
        }
    }

    private async Task CleanupAsync(CancellationToken stoppingToken)
    {
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _options.RetentionDays));
        var total = 0;
        try
        {
            int deleted;
            do
            {
                deleted = await _repository.DeleteOlderThanAsync(cutoff, DeleteBatchSize);
                total += deleted;
            } while (deleted == DeleteBatchSize && !stoppingToken.IsCancellationRequested);

            if (total > 0)
                _logger.LogInformation("Deleted {Count} request log entries older than {Days} days.",
                    total, _options.RetentionDays);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Request log cleanup failed after deleting {Count} entries; it will retry.", total);
        }
    }

    private void ReportDrops()
    {
        var dropped = _queue.TakeDroppedCount();
        if (dropped > 0)
            _logger.LogWarning(
                "{Count} request log entries were dropped because the queue was full (database too slow or down).",
                dropped);
    }
}
