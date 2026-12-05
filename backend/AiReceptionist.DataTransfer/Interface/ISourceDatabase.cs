using System.Data.Common;

namespace AiReceptionist.DataTransfer;

/// <summary>The database being copied from.</summary>
public interface ISourceDatabase : IDisposable
{
    /// <summary>Every table, by name as the source spells it, with its columns in order.</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> ListTables();

    /// <summary>A forward-only reader over the given columns of every row of <paramref name="table"/>.</summary>
    DbDataReader ReadRows(string table, IReadOnlyList<string> columns);

    long CountRows(string table);
}
