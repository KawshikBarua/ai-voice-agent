using System.Globalization;
using NpgsqlTypes;

namespace AiReceptionist.DataTransfer;

/// <summary>Turns a value read from SQL Server into what the PostgreSQL column takes: BIT into
/// boolean, NVARCHAR into text, and so on. Anything the schema does not use is refused by name, so
/// an unexpected type stops the copy instead of being written wrongly.</summary>
public static class ValueConverter
{
    public static NpgsqlDbType DbTypeFor(TargetColumn column) => column.DataType switch
    {
        "integer" => NpgsqlDbType.Integer,
        "bigint" => NpgsqlDbType.Bigint,
        "smallint" => NpgsqlDbType.Smallint,
        "boolean" => NpgsqlDbType.Boolean,
        "numeric" => NpgsqlDbType.Numeric,
        "double precision" => NpgsqlDbType.Double,
        "real" => NpgsqlDbType.Real,
        "timestamp without time zone" => NpgsqlDbType.Timestamp,
        "timestamp with time zone" => NpgsqlDbType.TimestampTz,
        "date" => NpgsqlDbType.Date,
        "time without time zone" => NpgsqlDbType.Time,
        "text" => NpgsqlDbType.Text,
        "character varying" => NpgsqlDbType.Varchar,
        "character" => NpgsqlDbType.Char,
        "bytea" => NpgsqlDbType.Bytea,
        "uuid" => NpgsqlDbType.Uuid,
        "jsonb" => NpgsqlDbType.Jsonb,
        "json" => NpgsqlDbType.Json,
        _ => throw new NotSupportedException($"Column {column.Name} has type '{column.DataType}', which this tool does not copy."),
    };

    public static object Convert(object value, NpgsqlDbType type) => type switch
    {
        NpgsqlDbType.Integer => System.Convert.ToInt32(value, CultureInfo.InvariantCulture),
        NpgsqlDbType.Bigint => System.Convert.ToInt64(value, CultureInfo.InvariantCulture),
        NpgsqlDbType.Smallint => System.Convert.ToInt16(value, CultureInfo.InvariantCulture),
        NpgsqlDbType.Boolean => System.Convert.ToBoolean(value, CultureInfo.InvariantCulture),
        NpgsqlDbType.Numeric => System.Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        NpgsqlDbType.Double => System.Convert.ToDouble(value, CultureInfo.InvariantCulture),
        NpgsqlDbType.Real => System.Convert.ToSingle(value, CultureInfo.InvariantCulture),
        NpgsqlDbType.Timestamp or NpgsqlDbType.Date => AsStored(value),
        NpgsqlDbType.TimestampTz => DateTime.SpecifyKind(AsStored(value), DateTimeKind.Utc),
        NpgsqlDbType.Time => value is TimeSpan t ? t : ((DateTime)value).TimeOfDay,
        NpgsqlDbType.Bytea => (byte[])value,
        NpgsqlDbType.Uuid => value is Guid g ? g : Guid.Parse(value.ToString()!),
        // PostgreSQL text cannot hold NUL, which NVARCHAR can.
        _ => (System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Replace("\0", ""),
    };

    /// <summary>DATETIME2 values arrive exactly as stored and are written unchanged. A value that
    /// carries an offset or the machine's zone is brought to UTC, which is what the columns hold.</summary>
    private static DateTime AsStored(object value) => value switch
    {
        DateTimeOffset o => o.UtcDateTime,
        DateTime { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        _ => (DateTime)value,
    };
}
