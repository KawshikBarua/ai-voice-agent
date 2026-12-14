using AiReceptionist.SuperAdmin.Models;
using Dapper;

namespace AiReceptionist.SuperAdmin.Data.Repositories;

public interface IPlatformAuthRepository
{
    /// <summary>Only ever returns SuperAdmin accounts: a tenant user's credentials must not open
    /// the platform console even though both live in the same Users table.</summary>
    Task<PlatformUser?> FindSuperAdminByEmailAsync(string email);

    /// <summary>The account's password hash as it is now, or null when it is no longer a super
    /// admin. Read on every signed-in request (see ConsoleSessions).</summary>
    Task<string?> SuperAdminPasswordHashAsync(int userId);
}

public class PlatformAuthRepository : IPlatformAuthRepository
{
    private readonly IDbConnectionFactory _db;
    public PlatformAuthRepository(IDbConnectionFactory db) => _db = db;

    public async Task<PlatformUser?> FindSuperAdminByEmailAsync(string email)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<PlatformUser>(@"
            SELECT Id, OrganizationId, FullName, Email, PasswordHash, Role
            FROM Users
            WHERE lower(Email) = lower(@email) AND Role = 'SuperAdmin' AND IsDeleted = false", new { email });
    }

    public async Task<string?> SuperAdminPasswordHashAsync(int userId)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT PasswordHash FROM Users WHERE Id = @userId AND Role = 'SuperAdmin' AND IsDeleted = false",
            new { userId });
    }
}
