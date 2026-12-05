using AiReceptionist.SuperAdmin.Data.Repositories.Interface;
using AiReceptionist.SuperAdmin.Models;
using Dapper;

namespace AiReceptionist.SuperAdmin.Data.Repositories;

/// <summary>
/// Queries for the request log page. Only the filters actually set become conditions, so each search
/// can use the index that fits it. Paging is by id ("older than"), which stays fast however deep you go.
/// </summary>
public class RequestLogReader : IRequestLogReader
{
    private readonly IDbConnectionFactory _db;

    public RequestLogReader(IDbConnectionFactory db) => _db = db;

    public async Task<(IReadOnlyList<RequestLogRow> Rows, bool HasMore)> SearchAsync(RequestLogFilter filter, int take)
    {
        var where = new List<string>();
        if (filter.OrgId is not null) where.Add("l.OrganizationId = @orgId");
        if (!string.IsNullOrWhiteSpace(filter.Source)) where.Add("l.Source = @source");
        if (filter.Outcome == "errors") where.Add("l.StatusCode >= 400");
        if (filter.Outcome == "failures") where.Add("l.StatusCode >= 500");
        if (!string.IsNullOrWhiteSpace(filter.Path)) where.Add(@"LOWER(l.Path) LIKE @path ESCAPE '\'");
        if (!string.IsNullOrWhiteSpace(filter.CallId)) where.Add("l.CallId = @callId");
        if (filter.From is not null) where.Add("l.OccurredAt >= @from");
        if (filter.To is not null) where.Add("l.OccurredAt < @toExclusive");
        if (filter.Before is not null) where.Add("l.Id < @before");

        var sql = $@"
            SELECT l.Id, l.OccurredAt, l.Source, l.OrganizationId, o.Name AS OrganizationName, l.CallId,
                   l.Method, l.Path, l.StatusCode, l.DurationMs
            FROM ApiRequestLogs l
            LEFT JOIN Organizations o ON o.Id = l.OrganizationId
            {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")}
            ORDER BY l.Id DESC
            OFFSET 0 ROWS FETCH NEXT @takePlusOne ROWS ONLY";

        using var conn = _db.Create();
        var rows = (await conn.QueryAsync<RequestLogRow>(sql, new
        {
            orgId = filter.OrgId,
            source = filter.Source?.Trim(),
            path = filter.Path is null ? null : "%" + EscapeLike(filter.Path.Trim().ToLowerInvariant()) + "%",
            callId = filter.CallId?.Trim(),
            from = filter.From?.Date,
            toExclusive = filter.To?.Date.AddDays(1),
            before = filter.Before,
            takePlusOne = take + 1,
        })).ToList();

        var hasMore = rows.Count > take;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        return (rows, hasMore);
    }

    public async Task<RequestLogDetail?> GetAsync(long id)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<RequestLogDetail>(@"
            SELECT l.*, o.Name AS OrganizationName
            FROM ApiRequestLogs l
            LEFT JOIN Organizations o ON o.Id = l.OrganizationId
            WHERE l.Id = @id", new { id });
    }

    /// <summary>Makes %, _ and the escape character itself match literally.</summary>
    private static string EscapeLike(string text) =>
        text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
