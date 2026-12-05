using AiReceptionist.Api.Data.Repositories.Interface;
using AiReceptionist.Api.Domain;
using Dapper;

namespace AiReceptionist.Api.Data.Repositories;

/// <summary>
/// Writes and trims ApiRequestLogs.
/// </summary>
public class RequestLogRepository : IRequestLogRepository
{
    private const string InsertSql = @"
        INSERT INTO ApiRequestLogs
            (OccurredAt, Source, OrganizationId, UserId, CallId, Method, Path, QueryString, StatusCode,
             DurationMs, RequestHeaders, RequestBody, RequestBytes, ResponseBody, ResponseBytes,
             ClientIp, UserAgent, TraceId, Error)
        VALUES
            (@OccurredAt, @Source, @OrganizationId, @UserId, @CallId, @Method, @Path, @QueryString, @StatusCode,
             @DurationMs, @RequestHeaders, @RequestBody, @RequestBytes, @ResponseBody, @ResponseBytes,
             @ClientIp, @UserAgent, @TraceId, @Error)";

    private const string DeleteSql = @"
        DELETE FROM ApiRequestLogs
        WHERE Id IN (
            SELECT Id FROM ApiRequestLogs
            WHERE OccurredAt < @cutoff
            ORDER BY Id
            OFFSET 0 ROWS FETCH NEXT @batchSize ROWS ONLY)";

    private readonly IDbConnectionFactory _db;

    public RequestLogRepository(IDbConnectionFactory db) => _db = db;

    public async Task InsertAsync(IReadOnlyCollection<ApiRequestLog> entries)
    {
        if (entries.Count == 0) return;
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();
        await conn.ExecuteAsync(InsertSql, entries, tx);
        tx.Commit();
    }

    public async Task<int> DeleteOlderThanAsync(DateTime cutoff, int batchSize)
    {
        using var conn = _db.Create();
        return await conn.ExecuteAsync(DeleteSql, new { cutoff, batchSize }, commandTimeout: 120);
    }
}
