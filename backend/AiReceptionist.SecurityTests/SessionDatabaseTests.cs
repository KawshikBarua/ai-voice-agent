using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using AiReceptionist.Shared;
using Dapper;
using Npgsql;

namespace AiReceptionist.SecurityTests;

/// <summary>
/// Ending a session while it is being renewed, which only a real database can show. Runs when
/// SECURITY_TESTS_DB holds a connection string to a local PostgreSQL database; it works in a schema
/// of its own there, dropped at the end, and touches nothing else.
/// </summary>
internal static class SessionDatabaseTests
{
    public const string Variable = "SECURITY_TESTS_DB";

    public static async Task RunAsync()
    {
        var given = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(given))
        {
            Console.WriteLine($"SKIP  signing out during a refresh (set {Variable} to a local database to run it)");
            return;
        }

        var schema = $"security_tests_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(given) { SearchPath = schema, ApplicationName = schema };
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException($"{Variable} must point at this computer, not {settings.Host}.");

        await using var db = new NpgsqlConnection(settings.ConnectionString);
        await db.OpenAsync();
        await db.ExecuteAsync($"CREATE SCHEMA {schema}");
        try
        {
            SchemaRunner.Apply(db);
            using var factory = new DbConnectionFactory(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:AiDB"] = settings.ConnectionString })
                .Build());
            var auth = new AuthRepository(factory);
            var user = await auth.RegisterOrganizationAsync(new Organization { Name = "Test" }, new User
            {
                FullName = "Some One", Email = "someone@x.test", Role = Roles.OrgAdmin,
                PasswordHash = "$2a$11$" + new string('x', 53),
            });

            await EndedDuringRefresh(db, settings.ConnectionString, auth, user, "signing out", (id, session) => auth.RevokeSessionAsync(id, session));
            await EndedDuringRefresh(db, settings.ConnectionString, auth, user, "a password reset", (id, _) => auth.RevokeAllForUserAsync(id));
        }
        finally
        {
            await db.ExecuteAsync($"DROP SCHEMA {schema} CASCADE");
        }
    }

    /// <summary>Holds the token's row so that a refresh stops halfway, has the session ended at that
    /// moment, then lets both finish.</summary>
    private static async Task EndedDuringRefresh(NpgsqlConnection db, string watch, AuthRepository auth, User user,
        string what, Func<int, Guid, Task> end)
    {
        var session = Guid.NewGuid();
        RefreshToken Token() => new()
        {
            UserId = user.Id, Token = Guid.NewGuid().ToString(), ExpiresAt = DateTime.UtcNow.AddDays(1), SessionId = session,
        };
        var (held, next) = (Token(), Token());
        await auth.StoreRefreshTokenAsync(held);

        Task<bool> refresh;
        Task ended;
        await using (var tx = await db.BeginTransactionAsync())
        {
            await db.ExecuteAsync("SELECT 1 FROM RefreshTokens WHERE Token = @hash FOR UPDATE",
                new { hash = TokenHash.Compute(held.Token) }, tx);
            refresh = auth.RotateRefreshTokenAsync(held.Token, next);
            await WaitForBlockedAsync(watch, 1);
            ended = end(user.Id, session);
            await WaitForBlockedAsync(watch, 2);
            await tx.RollbackAsync();
        }

        Check.That(await refresh, $"(setup) the refresh that {what} overlapped went through first");
        await ended;
        Check.That(!await auth.IsSessionLiveAsync(user.Id, user.OrganizationId, user.Role, session),
            $"{what} during a refresh still ends the session, new token included");
        Check.That(!await auth.RotateRefreshTokenAsync(next.Token, Token()), $"and after {what} that new token renews nothing");
    }

    /// <summary>On a connection of its own: inside a transaction PostgreSQL keeps showing the activity
    /// as it was when first asked.</summary>
    private static async Task WaitForBlockedAsync(string connectionString, int count)
    {
        await using var db = new NpgsqlConnection(connectionString);
        var name = new NpgsqlConnectionStringBuilder(connectionString).ApplicationName;
        for (var i = 0; i < 200; i++)
        {
            if (await db.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM pg_stat_activity WHERE application_name = @name AND wait_event_type = 'Lock'",
                    new { name }) >= count)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Expected {count} statement(s) waiting on a lock.");
    }
}
