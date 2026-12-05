using System.Data;
using System.Data.Common;
using Npgsql;

namespace AiReceptionist.Api.Data;

public interface IDbConnectionFactory
{
    IDbConnection Create();
}

/// <remarks>One <see cref="NpgsqlDataSource"/> for the life of the app: it owns the connection pool,
/// so every connection handed out comes from, and goes back to, the same pool.</remarks>
public sealed class DbConnectionFactory : IDbConnectionFactory, IDisposable
{
    /// <summary>
    /// How many statements each pooled connection keeps prepared when the connection string does not
    /// say. Enough for the statements every signed-in page repeats (the session check on every
    /// request, the polled endpoints, the request log insert) without the least-recently-used one
    /// being swapped out over and over. Each statement held takes a little memory on the PostgreSQL
    /// side, per connection; the pool opens connections only as load needs them.
    /// </summary>
    public const int DefaultAutoPrepare = 50;

    private readonly NpgsqlDataSource _dataSource;

    public DbConnectionFactory(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("AiDB")
            ?? throw new InvalidOperationException("Connection string 'AiDB' is not configured.");
        _dataSource = NpgsqlDataSource.Create(WithAutoPrepare(connectionString));
    }

    /// <summary>
    /// Turns on Npgsql's automatic preparation unless the connection string already sets
    /// Max Auto Prepare (0 there switches it off).
    ///
    /// Without it PostgreSQL plans every statement afresh on every call. For the short indexed
    /// queries this API mostly runs, planning is most of the work: measured locally, the session
    /// check behind every authenticated request took about 0.45 ms planned each time and 0.12 ms
    /// prepared. A statement is prepared on a connection after its fifth use there and stays
    /// prepared until the connection closes or less-used statements push it out.
    ///
    /// A prepared statement that reads <c>SELECT *</c> fails if the table gains a column while it is
    /// prepared. Schema changes only happen at start-up, and a release stops both apps before
    /// either starts on the new schema (deploy/vultr/release.sh), so no running process holds a
    /// statement prepared against an older schema. Change the schema by hand on a live server only
    /// with the apps stopped.
    /// </summary>
    public static string WithAutoPrepare(string connectionString)
    {
        var given = new DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (string key in given.Keys)
            if (key.Replace(" ", "").Equals("MaxAutoPrepare", StringComparison.OrdinalIgnoreCase))
                return connectionString;

        return new NpgsqlConnectionStringBuilder(connectionString) { MaxAutoPrepare = DefaultAutoPrepare }
            .ConnectionString;
    }

    public IDbConnection Create() => _dataSource.CreateConnection();

    public void Dispose() => _dataSource.Dispose();
}
