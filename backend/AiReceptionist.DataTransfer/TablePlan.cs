namespace AiReceptionist.DataTransfer;

/// <summary>How one PostgreSQL table is filled: from which SQL Server table, column for column.
/// Columns the redesign dropped are listed so the report can say what was left behind.</summary>
public sealed record TablePlan(
    TargetTable Table,
    string SourceTable,
    IReadOnlyList<(string Source, TargetColumn Target)> Columns,
    IReadOnlyList<string> DroppedSourceColumns);
