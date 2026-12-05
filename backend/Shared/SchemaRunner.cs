using System.Data;
using Dapper;

namespace AiReceptionist.Shared;

/// <summary>Brings a database up to <see cref="DatabaseSchema"/>. Both applications call this at
/// startup; it is safe to run any number of times and from both at once.</summary>
public static class SchemaRunner
{
    public static void Apply(IDbConnection db)
    {
        if (db.State != ConnectionState.Open) db.Open();
        using var tx = db.BeginTransaction();

        // Serializes the two applications. Released with the transaction, so a crash mid-way leaves
        // nothing half-applied and nothing locked.
        db.Execute("SELECT pg_advisory_xact_lock(@key)", new { key = DatabaseSchema.AdvisoryLockKey }, tx);
        db.Execute(DatabaseSchema.Script, transaction: tx, commandTimeout: 120);
        tx.Commit();
    }
}
