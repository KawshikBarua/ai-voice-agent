namespace AiReceptionist.DataTransfer;

/// <summary>What to copy from, what to copy to, and how careful to be about it.</summary>
public sealed record TransferOptions(
    string SourceConnectionString,
    string TargetConnectionString,
    bool DryRun,
    bool Overwrite)
{
    public const string Usage = """
        Copies the AiDB SQL Server database into the PostgreSQL schema.

          --from <connection string>   SQL Server (the current database)
          --to   <connection string>   PostgreSQL (created beforehand; the schema is applied here)
          --dry-run                    do everything, report, then roll back
          --overwrite                  empty every PostgreSQL table first (otherwise the target must be empty)

        Stop the API, the super admin console and the voice agent first, so nothing is written
        to SQL Server while it is being read.
        """;

    public static TransferOptions? Parse(IReadOnlyList<string> args)
    {
        string? from = null, to = null;
        bool dryRun = false, overwrite = false;

        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--from" when i + 1 < args.Count: from = args[++i]; break;
                case "--to" when i + 1 < args.Count: to = args[++i]; break;
                case "--dry-run": dryRun = true; break;
                case "--overwrite": overwrite = true; break;
                default: return null;
            }
        }

        return string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)
            ? null
            : new TransferOptions(from, to, dryRun, overwrite);
    }
}
