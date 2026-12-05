namespace AiReceptionist.DataTransfer;

/// <summary>A PostgreSQL table and its columns in order.</summary>
public sealed record TargetTable(string Name, IReadOnlyList<TargetColumn> Columns)
{
    public TargetColumn? IdentityColumn => Columns.FirstOrDefault(c => c.IsIdentity);
}
