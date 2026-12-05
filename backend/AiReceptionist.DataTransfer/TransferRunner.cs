using AiReceptionist.Shared;
using Dapper;
using Npgsql;

namespace AiReceptionist.DataTransfer;

/// <summary>
/// The whole transfer: apply the schema, match tables and columns by name (PostgreSQL keeps the
/// SQL Server names, lower-cased), copy in foreign-key order, move every identity sequence past the
/// copied ids, and compare row counts. Everything after the schema runs in one transaction, so a
/// failure anywhere leaves the PostgreSQL database exactly as it was.
/// </summary>
public sealed class TransferRunner
{
    /// <summary>The schema inserts this table's single row itself; the copied row replaces it.</summary>
    private const string SeededSingleton = "landingcontent";

    private readonly ISourceDatabase _source;
    private readonly NpgsqlConnection _target;
    private readonly TextWriter _out;

    public TransferRunner(ISourceDatabase source, NpgsqlConnection target, TextWriter output)
    {
        _source = source;
        _target = target;
        _out = output;
    }

    /// <returns>The process exit code: 0 when everything was copied and verified.</returns>
    public async Task<int> RunAsync(bool dryRun, bool overwrite)
    {
        _out.WriteLine("Applying the PostgreSQL schema...");
        SchemaRunner.Apply(_target);

        var tables = TargetCatalog.Load(_target);
        var sourceTables = _source.ListTables();
        var plans = Plan(tables, sourceTables, out var problems);
        if (problems.Count > 0) return Fail(problems);

        await using var tx = await _target.BeginTransactionAsync();

        if (overwrite)
        {
            _out.WriteLine("Emptying every PostgreSQL table (--overwrite)...");
            await _target.ExecuteAsync(
                $"TRUNCATE {string.Join(", ", tables.Select(t => Quote(t.Name)))} RESTART IDENTITY CASCADE", transaction: tx);
        }
        else
        {
            var occupied = new List<string>();
            foreach (var table in tables.Where(t => t.Name != SeededSingleton))
                if (await _target.ExecuteScalarAsync<bool>($"SELECT EXISTS (SELECT 1 FROM {Quote(table.Name)})", transaction: tx))
                    occupied.Add(table.Name);
            if (occupied.Count > 0)
                return Fail([$"The PostgreSQL database already has data in: {string.Join(", ", occupied)}. " +
                             "Point --to at a new database, or add --overwrite to replace what is there."]);
        }

        var landing = plans.FirstOrDefault(p => p.Table.Name == SeededSingleton);
        if (landing is not null && _source.CountRows(landing.SourceTable) > 0)
            await _target.ExecuteAsync($"DELETE FROM {Quote(SeededSingleton)}", transaction: tx);

        _out.WriteLine();
        _out.WriteLine("Copying (in foreign-key order):");
        foreach (var plan in plans)
        {
            try
            {
                var rows = await TableCopier.CopyAsync(_source, plan.SourceTable, _target, plan.Table, plan.Columns);
                _out.WriteLine($"  {plan.Table.Name,-34} {rows,12:N0} rows");
            }
            catch (PostgresException ex)
            {
                return Fail([
                    $"{plan.Table.Name}: {ex.MessageText}" +
                    (ex.Detail is null ? "" : $"\n    {ex.Detail}") +
                    (ex.Where is null ? "" : $"\n    at {ex.Where}") +
                    "\n    Nothing has been written. Fix the row in SQL Server (or see README.md) and run again.",
                ]);
            }
        }

        foreach (var table in tables.Where(t => t.IdentityColumn is not null))
        {
            // The next generated id follows the highest copied one, so new rows never collide.
            var column = table.IdentityColumn!.Name;
            await _target.ExecuteAsync($"""
                SELECT setval(pg_get_serial_sequence(@table, @column),
                              COALESCE((SELECT MAX({Quote(column)}) FROM {Quote(table.Name)}), 0) + 1, false)
                """, new { table = table.Name, column }, tx);
        }

        _out.WriteLine();
        _out.WriteLine("Verifying row counts...");
        var mismatches = new List<string>();
        foreach (var plan in plans)
        {
            var expected = _source.CountRows(plan.SourceTable);
            var actual = await _target.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Quote(plan.Table.Name)}", transaction: tx);
            if (expected != actual) mismatches.Add($"{plan.Table.Name}: SQL Server has {expected:N0} rows, PostgreSQL {actual:N0}");
        }
        if (mismatches.Count > 0) return Fail(mismatches);
        _out.WriteLine($"  All {plans.Count} tables match.");

        if (dryRun)
        {
            await tx.RollbackAsync();
            _out.WriteLine();
            _out.WriteLine("Dry run: everything above succeeded and was rolled back. Nothing was written.");
            return 0;
        }

        await tx.CommitAsync();
        _out.WriteLine();
        _out.WriteLine("Done. The data is in PostgreSQL.");
        return 0;
    }

    private List<TablePlan> Plan(
        IReadOnlyList<TargetTable> tables,
        IReadOnlyDictionary<string, IReadOnlyList<string>> sourceTables,
        out List<string> problems)
    {
        problems = [];
        var plans = new List<TablePlan>();
        var notInSource = new List<string>();

        foreach (var table in tables)
        {
            var sourceName = sourceTables.Keys.FirstOrDefault(k => Same(k, table.Name));
            if (sourceName is null)
            {
                notInSource.Add(table.Name);
                continue;
            }

            var sourceColumns = sourceTables[sourceName];
            var columns = table.Columns
                .Select(c => (Source: sourceColumns.FirstOrDefault(s => Same(s, c.Name)), Target: c))
                .Where(c => c.Source is not null)
                .Select(c => (c.Source!, c.Target))
                .ToList();

            var unfilled = table.Columns.Where(c => c.IsRequired && columns.All(m => m.Target != c)).Select(c => c.Name).ToList();
            if (unfilled.Count > 0)
                problems.Add($"{table.Name}: SQL Server has no value for required column(s) {string.Join(", ", unfilled)}.");

            var dropped = sourceColumns.Where(s => table.Columns.All(c => !Same(c.Name, s))).ToList();
            plans.Add(new TablePlan(table, sourceName, columns, dropped));
        }

        var leftBehind = sourceTables.Keys.Where(k => tables.All(t => !Same(t.Name, k))).OrderBy(k => k).ToList();

        _out.WriteLine();
        _out.WriteLine($"{plans.Count} tables to copy.");
        if (notInSource.Count > 0)
            _out.WriteLine($"Not in SQL Server, left as the schema creates them: {string.Join(", ", notInSource)}");
        if (leftBehind.Count > 0)
            _out.WriteLine($"SQL Server tables the new design does not keep (not copied): {string.Join(", ", leftBehind)}");
        foreach (var plan in plans.Where(p => p.DroppedSourceColumns.Count > 0))
            _out.WriteLine($"  {plan.Table.Name}: columns not kept: {string.Join(", ", plan.DroppedSourceColumns)}");

        return plans;
    }

    private int Fail(IEnumerable<string> problems)
    {
        _out.WriteLine();
        foreach (var problem in problems) _out.WriteLine("ERROR  " + problem);
        _out.WriteLine("Nothing was copied: the PostgreSQL data is as it was.");
        return 1;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}
