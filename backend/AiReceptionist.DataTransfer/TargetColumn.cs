namespace AiReceptionist.DataTransfer;

/// <summary>A column of a PostgreSQL table, as information_schema describes it.</summary>
public sealed record TargetColumn(string Name, string DataType, bool IsNullable, bool HasDefault, bool IsIdentity)
{
    /// <summary>Must be supplied by the copy: nothing else will fill it.</summary>
    public bool IsRequired => !IsNullable && !HasDefault && !IsIdentity;
}
