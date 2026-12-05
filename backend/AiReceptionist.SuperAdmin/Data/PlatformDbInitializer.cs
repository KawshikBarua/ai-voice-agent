using AiReceptionist.Shared;
using Dapper;
using Npgsql;

namespace AiReceptionist.SuperAdmin.Data;

/// <summary>Brings the shared database up to the current schema (idempotent). The tenant API runs the
/// same statements (see <see cref="DatabaseSchema"/>), so the two can start in either order: whichever
/// starts first creates everything, and the other finds it already there.</summary>
public static class PlatformDbInitializer
{
    public static void Initialize(IConfiguration configuration, ILogger logger)
    {
        var connectionString = configuration.GetConnectionString("AiDB")
            ?? throw new InvalidOperationException("Connection string 'AiDB' is not configured.");

        using var db = new NpgsqlConnection(connectionString);
        db.Open();

        SchemaRunner.Apply(db);

        // Sign-in reuses the shared Users table, so without a SuperAdmin row nobody can get in.
        // The tenant API seeds one on first run; say so rather than failing silently at the login form.
        var superAdmins = db.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM Users WHERE Role = 'SuperAdmin' AND NOT IsDeleted");
        if (superAdmins == 0)
            logger.LogWarning(
                "No SuperAdmin user exists yet, so nobody can sign in here. The tenant API seeds " +
                "superadmin@demo.com on first run, or insert a Users row with Role = 'SuperAdmin'.");

        logger.LogInformation("Database schema is ready ({Count} SuperAdmin account(s)).", superAdmins);
    }
}
