using System.Data;
using Npgsql;

namespace AiReceptionist.SuperAdmin.Data;

public interface IDbConnectionFactory
{
    IDbConnection Create();
}

/// <summary>Opens connections to the same AiDB the tenant API uses — the super admin app is a
/// second front end over one database, not a separate store.</summary>
/// <remarks>One <see cref="NpgsqlDataSource"/> for the life of the app: it owns the connection pool,
/// so every connection handed out comes from, and goes back to, the same pool.</remarks>
public sealed class DbConnectionFactory : IDbConnectionFactory, IDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    public DbConnectionFactory(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("AiDB")
            ?? throw new InvalidOperationException("Connection string 'AiDB' is not configured.");
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    public IDbConnection Create() => _dataSource.CreateConnection();

    public void Dispose() => _dataSource.Dispose();
}
