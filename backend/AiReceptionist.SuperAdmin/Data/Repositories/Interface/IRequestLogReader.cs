using AiReceptionist.SuperAdmin.Models;

namespace AiReceptionist.SuperAdmin.Data.Repositories.Interface;

/// <summary>Reads the API's request log (ApiRequestLogs). The console never writes to it.</summary>
public interface IRequestLogReader
{
    /// <summary>Newest first, at most <paramref name="take"/> rows, plus whether older ones exist.</summary>
    Task<(IReadOnlyList<RequestLogRow> Rows, bool HasMore)> SearchAsync(RequestLogFilter filter, int take);

    Task<RequestLogDetail?> GetAsync(long id);
}
