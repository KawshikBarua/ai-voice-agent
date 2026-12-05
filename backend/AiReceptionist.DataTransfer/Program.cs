using AiReceptionist.DataTransfer;
using Npgsql;

// Copies every table the PostgreSQL schema keeps from the SQL Server database into PostgreSQL, in
// one transaction, then checks the row counts. See README.md.
//
//   dotnet run --project backend/AiReceptionist.DataTransfer -- \
//       --from "Server=localhost\SQLEXPRESS;Database=AiDB;Trusted_Connection=True;TrustServerCertificate=True;" \
//       --to   "Host=localhost;Port=5432;Database=frontly;Username=frontly;Password=..." \
//       [--dry-run] [--overwrite]

var options = TransferOptions.Parse(args);
if (options is null)
{
    Console.Error.WriteLine(TransferOptions.Usage);
    return 2;
}

using var source = new SqlServerSource(options.SourceConnectionString);
await using var target = new NpgsqlConnection(options.TargetConnectionString);
await target.OpenAsync();

var runner = new TransferRunner(source, target, Console.Out);
return await runner.RunAsync(options.DryRun, options.Overwrite);
