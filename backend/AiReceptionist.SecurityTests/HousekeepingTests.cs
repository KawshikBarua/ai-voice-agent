using AiReceptionist.Api.Data;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace AiReceptionist.SecurityTests;

/// <summary>
/// The database settings and clean-up that keep the per-request session check cheap: statements are
/// prepared rather than planned on every call, and refresh tokens long past their expiry are deleted.
/// </summary>
internal static class HousekeepingTests
{
    public static async Task RunAsync()
    {
        AutoPrepareIsOnByDefault();
        ExplicitAutoPrepareIsKept();
        await PurgeKeepsAMonthAndWorksInBatches();
        await FailedPurgeDoesNotStopTheWorker();
    }

    private static void AutoPrepareIsOnByDefault()
    {
        var tuned = new NpgsqlConnectionStringBuilder(
            DbConnectionFactory.WithAutoPrepare("Host=db;Database=frontly;Username=app;Maximum Pool Size=40"));
        Check.That(tuned.MaxAutoPrepare == DbConnectionFactory.DefaultAutoPrepare,
            "statements are prepared automatically when the connection string does not say");
        Check.That(tuned.Host == "db" && tuned.Database == "frontly" && tuned.MaxPoolSize == 40,
            "turning it on keeps the rest of the connection string");
    }

    private static void ExplicitAutoPrepareIsKept()
    {
        var off = new NpgsqlConnectionStringBuilder(
            DbConnectionFactory.WithAutoPrepare("Host=db;Database=frontly;Max Auto Prepare=0"));
        var other = new NpgsqlConnectionStringBuilder(
            DbConnectionFactory.WithAutoPrepare("Host=db;Database=frontly;max auto prepare=7"));
        Check.That(off.MaxAutoPrepare == 0 && other.MaxAutoPrepare == 7,
            "a Max Auto Prepare in the connection string wins, 0 included, so it can be switched off");
    }

    private static (RefreshTokenPurgeWorker Worker, Fake Auth) Worker()
    {
        var (auth, fake) = Fake.Of<IAuthRepository>();
        var scopes = new ServiceCollection().AddScoped(_ => auth).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        return (new RefreshTokenPurgeWorker(scopes, NullLogger<RefreshTokenPurgeWorker>.Instance), fake);
    }

    private static async Task PurgeKeepsAMonthAndWorksInBatches()
    {
        var (worker, fake) = Worker();
        var answers = new Queue<int>([RefreshTokenPurgeWorker.BatchSize, 3]);
        fake.Answers["DeleteExpiredRefreshTokensAsync"] = _ => Task.FromResult(answers.Dequeue());

        var startedAt = DateTime.UtcNow;
        var deleted = await worker.PurgeAsync(CancellationToken.None);
        var finishedAt = DateTime.UtcNow;
        var calls = fake.Calls.Where(c => c.Method == "DeleteExpiredRefreshTokensAsync").ToList();

        Check.That(calls.Count == 2 && deleted == RefreshTokenPurgeWorker.BatchSize + 3,
            "the purge keeps deleting while batches come back full, and stops at the first short one");
        Check.That(calls.All(c => c.Args[0] is DateTime cutoff &&
                                  cutoff >= startedAt.AddDays(-30) && cutoff <= finishedAt.AddDays(-30)),
            "only tokens that expired more than 30 days ago are deleted");
    }

    private static async Task FailedPurgeDoesNotStopTheWorker()
    {
        var (worker, fake) = Worker();
        fake.Answers["DeleteExpiredRefreshTokensAsync"] = _ => Task.FromException<int>(new TimeoutException());
        var threw = false;
        try { await worker.PurgeAsync(CancellationToken.None); }
        catch { threw = true; }
        Check.That(!threw, "a failed purge is logged, not thrown, so the next day's still runs");
    }
}
