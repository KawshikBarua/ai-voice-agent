using Npgsql;

namespace AiReceptionist.DataTransfer;

/// <summary>Streams one table from the source into PostgreSQL with binary COPY.</summary>
public static class TableCopier
{
    /// <returns>The number of rows written.</returns>
    public static async Task<long> CopyAsync(
        ISourceDatabase source, string sourceTable, NpgsqlConnection target, TargetTable table,
        IReadOnlyList<(string Source, TargetColumn Target)> columns)
    {
        var types = columns.Select(c => ValueConverter.DbTypeFor(c.Target)).ToArray();
        var copy = $"COPY {table.Name} ({string.Join(", ", columns.Select(c => c.Target.Name))}) FROM STDIN (FORMAT BINARY)";

        using var reader = source.ReadRows(sourceTable, columns.Select(c => c.Source).ToList());
        await using var importer = await target.BeginBinaryImportAsync(copy);

        while (await reader.ReadAsync())
        {
            await importer.StartRowAsync();
            for (var i = 0; i < columns.Count; i++)
            {
                var value = reader.GetValue(i);
                if (value is DBNull) await importer.WriteNullAsync();
                else await importer.WriteAsync(ValueConverter.Convert(value, types[i]), types[i]);
            }
        }

        return (long)await importer.CompleteAsync();
    }
}
