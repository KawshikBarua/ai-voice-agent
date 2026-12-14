using System.Data;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Domain;
using Dapper;

namespace AiReceptionist.Api.Data.Repositories;

public interface IAuthRepository
{
    Task<User?> FindByEmailAsync(string email);
    Task<User?> FindByIdAsync(int id);
    Task StoreRefreshTokenAsync(RefreshToken token);
    Task<RefreshToken?> FindRefreshTokenAsync(string token);
    /// <summary>Revokes a token. True only for the one caller that actually changed it, so two
    /// simultaneous rotations of the same token cannot both succeed.</summary>
    Task<bool> RevokeRefreshTokenAsync(string token);

    /// <summary>Swaps a refresh token for the next one in a single transaction: the presented token is
    /// revoked and <paramref name="next"/> stored, or neither happens. False when another request
    /// rotated the token first. Doing both at once leaves no moment in which the session has no live
    /// token, so requests running alongside a refresh are never refused by SessionCheck.</summary>
    Task<bool> RotateRefreshTokenAsync(string presented, RefreshToken next);

    /// <summary>Ends one sign-in session: every refresh token it holds is revoked, and with them every
    /// access token issued to it (SessionCheck refuses those on their next request).</summary>
    Task RevokeSessionAsync(int userId, Guid sessionId);

    /// <summary>Revokes every outstanding refresh token for a user, and so ends every session they
    /// have. Used when an already-revoked token is replayed (the token leaked, so the whole family
    /// is burned), after a password reset, and when the organization is found disabled.</summary>
    Task RevokeAllForUserAsync(int userId);

    /// <summary>
    /// Whether an access token may still be honoured: the session still has a live refresh token,
    /// and the user it names still exists, still belongs to <paramref name="orgId"/>, still has
    /// <paramref name="role"/>, and their organization is still active. Run on every authenticated
    /// request, so each of those changes takes effect immediately rather than when the token expires.
    /// </summary>
    Task<bool> IsSessionLiveAsync(int userId, int orgId, string role, Guid sessionId);

    /// <summary>Deletes up to <paramref name="batchSize"/> refresh tokens that expired before
    /// <paramref name="expiredBefore"/>, oldest first, and returns how many went. An expired token is
    /// refused before anything else is checked, so deleting it changes nothing a client can see.</summary>
    Task<int> DeleteExpiredRefreshTokensAsync(DateTime expiredBefore, int batchSize);

    Task UpdatePasswordAsync(int userId, string passwordHash);

    /// <summary>True if an active user already owns this email (case-insensitive, matches the
    /// unique index on Users.Email WHERE IsDeleted = false).</summary>
    Task<bool> EmailExistsAsync(string email);

    /// <summary>Registers a new client business: inserts the Organization and its first admin
    /// User in a single transaction so a half-created tenant can never be left behind. Returns the
    /// created user with its generated Id and OrganizationId populated.</summary>
    Task<User> RegisterOrganizationAsync(Organization org, User admin);

    /// <summary>False when the super admin console has disabled the organization (typically for
    /// non-payment). Checked at sign-in and at token refresh, and as part of IsSessionLiveAsync on
    /// every request, so a disabled tenant loses access at once.</summary>
    Task<bool> IsOrganizationActiveAsync(int orgId);
}

public class AuthRepository : IAuthRepository
{
    private readonly IDbConnectionFactory _db;
    public AuthRepository(IDbConnectionFactory db) => _db = db;

    public async Task<User?> FindByEmailAsync(string email)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<User>(
            "SELECT * FROM Users WHERE lower(Email) = lower(@email) AND IsDeleted = false", new { email });
    }

    public async Task<User?> FindByIdAsync(int id)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<User>(
            "SELECT * FROM Users WHERE Id = @id AND IsDeleted = false", new { id });
    }

    public async Task<bool> IsOrganizationActiveAsync(int orgId)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<bool>(
            "SELECT IsActive FROM Organizations WHERE Id = @orgId AND IsDeleted = false",
            new { orgId });
    }

    // Refresh tokens are stored as SHA-256 hashes (see TokenHash) — the raw value never
    // touches the database, so a leaked backup cannot be replayed as a live session.
    private const string InsertRefreshToken =
        "INSERT INTO RefreshTokens (UserId, Token, ExpiresAt, Persistent, SessionId) " +
        "VALUES (@UserId, @Token, @ExpiresAt, @Persistent, @SessionId)";

    private static object RefreshTokenRow(RefreshToken token) =>
        new { token.UserId, Token = TokenHash.Compute(token.Token), token.ExpiresAt, token.Persistent, token.SessionId };

    public async Task StoreRefreshTokenAsync(RefreshToken token)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(InsertRefreshToken, RefreshTokenRow(token));
    }

    public async Task<RefreshToken?> FindRefreshTokenAsync(string token)
    {
        using var conn = _db.Create();
        return await conn.QueryFirstOrDefaultAsync<RefreshToken>(
            "SELECT * FROM RefreshTokens WHERE Token = @hash ORDER BY Id DESC LIMIT 1",
            new { hash = TokenHash.Compute(token) });
    }

    public async Task<bool> RevokeRefreshTokenAsync(string token)
    {
        using var conn = _db.Create();
        return await conn.ExecuteAsync(
            "UPDATE RefreshTokens SET Revoked = true WHERE Token = @hash AND Revoked = false",
            new { hash = TokenHash.Compute(token) }) > 0;
    }

    /// <summary>
    /// Makes renewing and ending one user's sessions take turns, until the transaction ends. Without
    /// it, a sign-out landing in the middle of a refresh could not see the token being added, and
    /// left it live. Must be a statement of its own: the next statement then sees everything the
    /// transaction it waited for committed.
    /// </summary>
    private static Task LockSessionsAsync(IDbConnection conn, IDbTransaction tx, int userId) =>
        conn.ExecuteAsync("SELECT 1 FROM Users WHERE Id = @userId FOR NO KEY UPDATE", new { userId }, tx);

    public async Task<bool> RotateRefreshTokenAsync(string presented, RefreshToken next)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();
        await LockSessionsAsync(conn, tx, next.UserId);

        // A second rotation of the same token waits above, then finds it already revoked and stops.
        var revoked = await conn.ExecuteAsync(
            "UPDATE RefreshTokens SET Revoked = true WHERE Token = @hash AND Revoked = false",
            new { hash = TokenHash.Compute(presented) }, tx);
        if (revoked == 0)
        {
            tx.Rollback();
            return false;
        }

        await conn.ExecuteAsync(InsertRefreshToken, RefreshTokenRow(next), tx);
        tx.Commit();
        return true;
    }

    public async Task RevokeSessionAsync(int userId, Guid sessionId)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();
        await LockSessionsAsync(conn, tx, userId);
        await conn.ExecuteAsync(
            "UPDATE RefreshTokens SET Revoked = true WHERE UserId = @userId AND SessionId = @sessionId AND Revoked = false",
            new { userId, sessionId }, tx);
        tx.Commit();
    }

    public async Task<bool> IsSessionLiveAsync(int userId, int orgId, string role, Guid sessionId)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (
                SELECT 1
                FROM Users u
                JOIN Organizations o ON o.Id = u.OrganizationId
                WHERE u.Id = @userId AND NOT u.IsDeleted
                  AND u.OrganizationId = @orgId AND u.Role = @role
                  AND o.IsActive AND NOT o.IsDeleted
                  AND EXISTS (
                      SELECT 1 FROM RefreshTokens r
                      WHERE r.SessionId = @sessionId AND r.UserId = u.Id
                        AND NOT r.Revoked AND r.ExpiresAt > (now() AT TIME ZONE 'utc')))",
            new { userId, orgId, role, sessionId });
    }

    public async Task<int> DeleteExpiredRefreshTokensAsync(DateTime expiredBefore, int batchSize)
    {
        using var conn = _db.Create();
        return await conn.ExecuteAsync(@"
            DELETE FROM RefreshTokens
            WHERE Id IN (
                SELECT Id FROM RefreshTokens
                WHERE ExpiresAt < @expiredBefore
                ORDER BY Id
                LIMIT @batchSize)",
            new { expiredBefore, batchSize }, commandTimeout: 120);
    }

    public async Task RevokeAllForUserAsync(int userId)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();
        await LockSessionsAsync(conn, tx, userId);
        await conn.ExecuteAsync(
            "UPDATE RefreshTokens SET Revoked = true WHERE UserId = @userId AND Revoked = false", new { userId }, tx);
        tx.Commit();
    }

    public async Task UpdatePasswordAsync(int userId, string passwordHash)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync("UPDATE Users SET PasswordHash = @passwordHash WHERE Id = @userId",
            new { userId, passwordHash });
    }

    public async Task<bool> EmailExistsAsync(string email)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Users WHERE lower(Email) = lower(@email) AND IsDeleted = false", new { email }) > 0;
    }

    public async Task<User> RegisterOrganizationAsync(Organization org, User admin)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();

        var orgId = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Organizations (Name, Industry, Phone, Email)
            VALUES (@Name, @Industry, @Phone, @Email)
            RETURNING Id", org, tx);

        admin.OrganizationId = orgId;
        admin.Id = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Users (OrganizationId, FullName, Email, PasswordHash, Role, EmailVerified)
            VALUES (@OrganizationId, @FullName, @Email, @PasswordHash, @Role, false)
            RETURNING Id", admin, tx);

        tx.Commit();
        return admin;
    }
}
