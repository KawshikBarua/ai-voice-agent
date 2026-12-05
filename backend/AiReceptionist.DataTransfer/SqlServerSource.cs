using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace AiReceptionist.DataTransfer;

/// <summary>The current SQL Server database (the dbo schema).</summary>
public sealed class SqlServerSource : ISourceDatabase
{
    private readonly SqlConnection _connection;

    public SqlServerSource(string connectionString)
    {
        _connection = new SqlConnection(connectionString);
        _connection.Open();
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> ListTables()
    {
        using var command = new SqlCommand("""
            SELECT c.TABLE_NAME, c.COLUMN_NAME
            FROM INFORMATION_SCHEMA.COLUMNS c
            JOIN INFORMATION_SCHEMA.TABLES t
              ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
            WHERE t.TABLE_TYPE = 'BASE TABLE' AND c.TABLE_SCHEMA = 'dbo'
            ORDER BY c.TABLE_NAME, c.ORDINAL_POSITION
            """, _connection);

        var tables = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var table = reader.GetString(0);
            if (!tables.TryGetValue(table, out var columns)) tables[table] = columns = [];
            columns.Add(reader.GetString(1));
        }

        return tables.ToDictionary(t => t.Key, t => (IReadOnlyList<string>)t.Value, StringComparer.OrdinalIgnoreCase);
    }

    public DbDataReader ReadRows(string table, IReadOnlyList<string> columns)
    {
        var command = new SqlCommand(
            $"SELECT {string.Join(", ", columns.Select(Quote))} FROM [dbo].{Quote(table)}", _connection)
        {
            CommandTimeout = 0,
        };
        // Sequential access streams large text columns instead of buffering whole rows.
        return command.ExecuteReader(CommandBehavior.SequentialAccess);
    }

    public long CountRows(string table)
    {
        using var command = new SqlCommand($"SELECT COUNT_BIG(*) FROM [dbo].{Quote(table)}", _connection) { CommandTimeout = 0 };
        return (long)command.ExecuteScalar();
    }

    public void Dispose() => _connection.Dispose();

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
}
