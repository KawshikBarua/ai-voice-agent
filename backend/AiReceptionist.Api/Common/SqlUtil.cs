namespace AiReceptionist.Api.Common;

public static class SqlUtil
{
    /// <summary>Escapes LIKE/ILIKE wildcards in user/caller-supplied text so "%" and "_" match
    /// literally instead of matching everything. Backslash is PostgreSQL's default LIKE escape
    /// character, so it is escaped first and no ESCAPE clause is needed in the query.</summary>
    public static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
