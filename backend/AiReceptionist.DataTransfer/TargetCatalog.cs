using Dapper;
using Npgsql;

namespace AiReceptionist.DataTransfer;

/// <summary>The tables of the PostgreSQL schema, ordered so that every table comes after the tables
/// its foreign keys point at. Copying in this order means no constraint has to be switched off.</summary>
public static class TargetCatalog
{
    public static IReadOnlyList<TargetTable> Load(NpgsqlConnection db)
    {
        var columns = db.Query<(string Table, string Column, string DataType, string Nullable, string? Default, string Identity)>("""
            SELECT table_name, column_name, data_type, is_nullable, column_default, is_identity
            FROM information_schema.columns
            WHERE table_schema = 'public' AND is_generated = 'NEVER'
            ORDER BY table_name, ordinal_position
            """);

        var tables = columns
            .GroupBy(c => c.Table)
            .ToDictionary(g => g.Key, g => new TargetTable(g.Key, g
                .Select(c => new TargetColumn(c.Column, c.DataType, c.Nullable == "YES", c.Default is not null, c.Identity == "YES"))
                .ToList()));

        var references = db.Query<(string Child, string Parent)>("""
            SELECT DISTINCT child.relname, parent.relname
            FROM pg_constraint fk
            JOIN pg_class child ON child.oid = fk.conrelid
            JOIN pg_class parent ON parent.oid = fk.confrelid
            WHERE fk.contype = 'f' AND fk.connamespace = 'public'::regnamespace
              AND fk.conrelid <> fk.confrelid
            """).ToList();

        return InDependencyOrder(tables, references);
    }

    private static List<TargetTable> InDependencyOrder(
        Dictionary<string, TargetTable> tables, List<(string Child, string Parent)> references)
    {
        var waitingOn = tables.Keys.ToDictionary(t => t, t => references.Where(r => r.Child == t).Select(r => r.Parent).ToHashSet());
        var ordered = new List<TargetTable>();

        while (waitingOn.Count > 0)
        {
            var ready = waitingOn.Where(w => w.Value.Count == 0).Select(w => w.Key).OrderBy(t => t, StringComparer.Ordinal).ToList();
            if (ready.Count == 0)
                throw new InvalidOperationException(
                    "The foreign keys between these tables form a cycle, so no copy order exists: " +
                    string.Join(", ", waitingOn.Keys.OrderBy(t => t)));

            foreach (var table in ready)
            {
                ordered.Add(tables[table]);
                waitingOn.Remove(table);
                foreach (var others in waitingOn.Values) others.Remove(table);
            }
        }

        return ordered;
    }
}
