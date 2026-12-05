using AiReceptionist.Api.Common;
using Dapper;

namespace AiReceptionist.Api.Data.Repositories;

/// <summary>Where a reset stands. Stored as text so the log reads plainly in SQL.</summary>
public static class PasswordResetStatus
{
    /// <summary>Emailed (or queued to be) and not yet used.</summary>
    public const string Pending = "Pending";
    /// <summary>The temporary password was accepted once; the user must now choose a new one.</summary>
    public const string Used = "Used";
    /// <summary>A new password was set. The end of a successful reset.</summary>
    public const string Completed = "Completed";
    /// <summary>Ran out of time before it was used, or before a new password was chosen.</summary>
    public const string Expired = "Expired";
    /// <summary>A newer reset was asked for, so this one no longer works.</summary>
    public const string Superseded = "Superseded";
    /// <summary>The user signed in with their own password, so the temporary one was withdrawn.</summary>
    public const string Cancelled = "Cancelled";
    /// <summary>Too many wrong guesses at the temporary password.</summary>
    public const string Locked = "Locked";
    /// <summary>The email could not be sent, so nobody holds the temporary password.</summary>
    public const string EmailFailed = "EmailFailed";
}

/// <summary>One row of the reset log (PasswordResets). Nothing is ever deleted: the table is the
/// record of who asked for a reset, from where, and what became of it.</summary>
public class PasswordReset
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int OrganizationId { get; set; }
    public string TempPasswordHash { get; set; } = "";
    public string Status { get; set; } = PasswordResetStatus.Pending;
    public DateTime RequestedAt { get; set; }
    public string? RequestedIp { get; set; }
    public string? RequestedUserAgent { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? EmailSentAt { get; set; }
    public string? EmailError { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime? UsedAt { get; set; }
    public string? UsedIp { get; set; }
    public DateTime? ChangeTokenExpiresAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? CompletedIp { get; set; }
    public string? ClosedReason { get; set; }
}

public interface IPasswordResetRepository
{
    /// <summary>Resets requested for a user since <paramref name="sinceUtc"/>, whatever became of
    /// them — the per-account cap on reset emails.</summary>
    Task<int> CountRequestedSinceAsync(int userId, DateTime sinceUtc);

    /// <summary>Records a new reset and withdraws any the user still had open, in one transaction,
    /// so only the newest temporary password ever works. Returns the new row's id.</summary>
    Task<int> CreateAsync(PasswordReset reset);

    Task MarkEmailSentAsync(int id);

    /// <summary>Closes the reset: an email that never arrived leaves a password nobody holds.</summary>
    Task MarkEmailFailedAsync(int id, string error);

    /// <summary>The user's reset whose temporary password can still be signed in with, if any.
    /// Resets past their time are marked Expired on the way.</summary>
    Task<PasswordReset?> FindPendingAsync(int userId);

    /// <summary>Counts a wrong guess at the temporary password and locks the reset once
    /// <paramref name="maxAttempts"/> is reached. Returns true when this guess locked it.</summary>
    Task<bool> RecordFailedAttemptAsync(int id, int maxAttempts);

    /// <summary>Spends the temporary password: Pending becomes Used and the change token is stored.
    /// False when another request got there first, so the password works exactly once.</summary>
    Task<bool> ConsumeAsync(int id, string changeToken, DateTime changeTokenExpiresAt, string? ip);

    /// <summary>The reset a change token was issued for, while the token can still be redeemed.</summary>
    Task<PasswordReset?> FindByChangeTokenAsync(string changeToken);

    /// <summary>Sets the new password and closes the reset in one transaction. False if the token
    /// was already redeemed or has run out, in which case nothing changes.</summary>
    Task<bool> CompleteAsync(int id, int userId, string newPasswordHash, string? ip);

    /// <summary>Withdraws every open reset for a user (Pending or Used).</summary>
    Task CancelOpenAsync(int userId, string reason);
}

public class PasswordResetRepository : IPasswordResetRepository
{
    private readonly IDbConnectionFactory _db;
    public PasswordResetRepository(IDbConnectionFactory db) => _db = db;

    public async Task<int> CountRequestedSinceAsync(int userId, DateTime sinceUtc)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM PasswordResets WHERE UserId = @userId AND RequestedAt >= @sinceUtc",
            new { userId, sinceUtc });
    }

    public async Task<int> CreateAsync(PasswordReset reset)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();

        await conn.ExecuteAsync(@"
            UPDATE PasswordResets
               SET Status = @superseded, ClosedReason = 'A newer reset was requested', ChangeTokenHash = NULL
             WHERE UserId = @UserId AND Status IN (@pending, @used)",
            new
            {
                reset.UserId,
                superseded = PasswordResetStatus.Superseded,
                pending = PasswordResetStatus.Pending,
                used = PasswordResetStatus.Used,
            }, tx);

        var id = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO PasswordResets
                (UserId, OrganizationId, TempPasswordHash, Status, RequestedAt, RequestedIp, RequestedUserAgent, ExpiresAt)
            VALUES (@UserId, @OrganizationId, @TempPasswordHash, @Status, @RequestedAt, @RequestedIp, @RequestedUserAgent, @ExpiresAt)
            RETURNING Id",
            reset, tx);

        tx.Commit();
        return id;
    }

    public async Task MarkEmailSentAsync(int id)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync("UPDATE PasswordResets SET EmailSentAt = (now() AT TIME ZONE 'utc') WHERE Id = @id", new { id });
    }

    public async Task MarkEmailFailedAsync(int id, string error)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE PasswordResets
               SET Status = CASE WHEN Status = @pending THEN @failed ELSE Status END,
                   EmailError = @error, ClosedReason = 'The email could not be sent'
             WHERE Id = @id",
            new
            {
                id,
                error = error.Length > 500 ? error[..500] : error,
                pending = PasswordResetStatus.Pending,
                failed = PasswordResetStatus.EmailFailed,
            });
    }

    public async Task<PasswordReset?> FindPendingAsync(int userId)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE PasswordResets SET Status = @expired, ClosedReason = 'Not used in time'
             WHERE UserId = @userId AND Status = @pending AND ExpiresAt <= (now() AT TIME ZONE 'utc')",
            new { userId, expired = PasswordResetStatus.Expired, pending = PasswordResetStatus.Pending });

        return await conn.QueryFirstOrDefaultAsync<PasswordReset>(@"
            SELECT * FROM PasswordResets
             WHERE UserId = @userId AND Status = @pending AND ExpiresAt > (now() AT TIME ZONE 'utc')
             ORDER BY Id DESC
            LIMIT 1",
            new { userId, pending = PasswordResetStatus.Pending });
    }

    public async Task<bool> RecordFailedAttemptAsync(int id, int maxAttempts)
    {
        using var conn = _db.Create();
        var status = await conn.ExecuteScalarAsync<string?>(@"
            UPDATE PasswordResets
               SET FailedAttempts = FailedAttempts + 1,
                   Status = CASE WHEN FailedAttempts + 1 >= @maxAttempts THEN @locked ELSE Status END,
                   ClosedReason = CASE WHEN FailedAttempts + 1 >= @maxAttempts
                                       THEN 'Too many wrong temporary passwords' ELSE ClosedReason END
             WHERE Id = @id AND Status = @pending
            RETURNING Status",
            new { id, maxAttempts, locked = PasswordResetStatus.Locked, pending = PasswordResetStatus.Pending });
        return status == PasswordResetStatus.Locked;
    }

    public async Task<bool> ConsumeAsync(int id, string changeToken, DateTime changeTokenExpiresAt, string? ip)
    {
        using var conn = _db.Create();
        // The WHERE is the guarantee: of two requests racing with the same password, one update
        // finds the row Pending and the other finds it already Used.
        return await conn.ExecuteAsync(@"
            UPDATE PasswordResets
               SET Status = @used, UsedAt = (now() AT TIME ZONE 'utc'), UsedIp = @ip,
                   ChangeTokenHash = @hash, ChangeTokenExpiresAt = @changeTokenExpiresAt
             WHERE Id = @id AND Status = @pending AND ExpiresAt > (now() AT TIME ZONE 'utc')",
            new
            {
                id,
                ip,
                hash = TokenHash.Compute(changeToken),
                changeTokenExpiresAt,
                used = PasswordResetStatus.Used,
                pending = PasswordResetStatus.Pending,
            }) == 1;
    }

    public async Task<PasswordReset?> FindByChangeTokenAsync(string changeToken)
    {
        using var conn = _db.Create();
        return await conn.QueryFirstOrDefaultAsync<PasswordReset>(@"
            SELECT * FROM PasswordResets
             WHERE ChangeTokenHash = @hash AND Status = @used AND ChangeTokenExpiresAt > (now() AT TIME ZONE 'utc')
            LIMIT 1",
            new { hash = TokenHash.Compute(changeToken), used = PasswordResetStatus.Used });
    }

    public async Task<bool> CompleteAsync(int id, int userId, string newPasswordHash, string? ip)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();

        var closed = await conn.ExecuteAsync(@"
            UPDATE PasswordResets
               SET Status = @completed, CompletedAt = (now() AT TIME ZONE 'utc'), CompletedIp = @ip, ChangeTokenHash = NULL
             WHERE Id = @id AND UserId = @userId AND Status = @used AND ChangeTokenExpiresAt > (now() AT TIME ZONE 'utc')",
            new { id, userId, ip, completed = PasswordResetStatus.Completed, used = PasswordResetStatus.Used }, tx);
        if (closed != 1)
        {
            tx.Rollback();
            return false;
        }

        // Reading the code out of the inbox proves the address is theirs.
        await conn.ExecuteAsync(
            "UPDATE Users SET PasswordHash = @newPasswordHash, EmailVerified = true WHERE Id = @userId",
            new { userId, newPasswordHash }, tx);

        tx.Commit();
        return true;
    }

    public async Task CancelOpenAsync(int userId, string reason)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE PasswordResets SET Status = @cancelled, ClosedReason = @reason, ChangeTokenHash = NULL
             WHERE UserId = @userId AND Status IN (@pending, @used)",
            new
            {
                userId,
                reason,
                cancelled = PasswordResetStatus.Cancelled,
                pending = PasswordResetStatus.Pending,
                used = PasswordResetStatus.Used,
            });
    }
}
