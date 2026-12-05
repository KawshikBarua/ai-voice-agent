using System.Data;
using System.Runtime.CompilerServices;
using Dapper;

namespace AiReceptionist.Shared;

/// <summary>
/// Npgsql settings that have to be in place before the first connection opens, applied as the
/// assembly loads so no code path can open a connection first.
/// </summary>
internal static class NpgsqlSettings
{
    /// <summary>
    /// Dates are stored as <c>timestamp</c> (no time zone), like SQL Server's DATETIME2: each value
    /// means what the code meant by it, UTC for most columns and the business's local time for
    /// appointment slots. Npgsql's newer behaviour ties DateTime.Kind to a column type and throws on
    /// a mismatch (a local slot time written to a UTC column, or the reverse); legacy behaviour reads
    /// and writes a DateTime as-is, which is exactly what this code was written against.
    ///
    /// Dapper leaves a DateTime parameter's type unset, so a NULL date (an optional filter, an
    /// unset cursor) would reach PostgreSQL with no type at all and fail to prepare. Mapping
    /// DateTime to DateTime2 makes Dapper declare it, and Npgsql sends it as <c>timestamp</c>.
    /// </summary>
    [ModuleInitializer]
    internal static void Apply()
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
        SqlMapper.AddTypeMap(typeof(DateTime), DbType.DateTime2);
        SqlMapper.AddTypeMap(typeof(DateTime?), DbType.DateTime2);
    }
}
