using AiReceptionist.Api.Domain;

namespace AiReceptionist.Api.Data.Repositories.Interface;

public interface IRequestLogRepository
{
    /// <summary>Writes the entries in one transaction.</summary>
    Task InsertAsync(IReadOnlyCollection<ApiRequestLog> entries);

    /// <summary>Deletes up to <paramref name="batchSize"/> entries older than <paramref name="cutoff"/>
    /// and returns how many went. Small batches keep each delete short.</summary>
    Task<int> DeleteOlderThanAsync(DateTime cutoff, int batchSize);
}
