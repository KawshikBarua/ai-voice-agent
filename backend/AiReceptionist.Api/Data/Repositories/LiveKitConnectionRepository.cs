using AiReceptionist.Api.Common;
using AiReceptionist.Api.Domain;
using Dapper;
using Microsoft.Extensions.Caching.Memory;

namespace AiReceptionist.Api.Data.Repositories;

/// <summary>Single, platform-wide LiveKit connection (one project for all tenants). Stored as a
/// single row; <see cref="GetEffectiveAsync"/> merges it with appsettings so the keys can live in the
/// database while still honouring an appsettings value as a fallback.</summary>
public interface ILiveKitConnectionRepository
{
    /// <summary>The stored row exactly as saved (null before the first save). Used by the
    /// admin screens that edit the connection.</summary>
    Task<LiveKitConnection?> GetAsync();

    /// <summary>Runtime view: the stored row with any empty field filled from appsettings
    /// (LiveKit:*). Never null. Used everywhere the keys are actually needed.</summary>
    Task<LiveKitConnection> GetEffectiveAsync();

    Task UpsertAsync(LiveKitConnection connection, int? userId);
}

public class LiveKitConnectionRepository : ILiveKitConnectionRepository
{
    private readonly IDbConnectionFactory _db;
    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<LiveKitConnectionRepository> _logger;

    /// <summary>Set once the configuration/console key mismatch has been reported, so it is said
    /// once per process rather than on every cache refill.</summary>
    private static int _mismatchReported;

    public LiveKitConnectionRepository(IDbConnectionFactory db, IConfiguration config, IMemoryCache cache,
        ILogger<LiveKitConnectionRepository> logger)
    {
        _db = db;
        _config = config;
        _cache = cache;
        _logger = logger;
    }

    public async Task<LiveKitConnection?> GetAsync()
    {
        using var conn = _db.Create();
        var row = await conn.QuerySingleOrDefaultAsync<LiveKitConnection>(
            "SELECT * FROM LiveKitConnection ORDER BY Id LIMIT 1");
        if (row is null || string.IsNullOrEmpty(row.ApiSecret)) return row;

        row.ApiSecret = SecretProtector.Unprotect(_config, row.ApiSecret);
        if (row.ApiSecret is null)
            _logger.LogError(
                "The stored LiveKit secret cannot be decrypted. Restore the original {Key}, or enter the " +
                "secret again in the super admin console.", SecretProtector.ConfigKey);
        return row;
    }

    /// <summary>
    /// Cached in this process's memory, not the shared cache: the row carries the project's API
    /// secret — the credential for every tenant's calls — and the shared cache is plain JSON in
    /// Redis. The merge with appsettings is done before caching, so a hit needs no work at all.
    /// </summary>
    public async Task<LiveKitConnection> GetEffectiveAsync() =>
        await _cache.GetOrCreateAsync(CacheKeys.LiveKitConnection, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheTtl.Secret;
            return LoadEffectiveAsync();
        }) ?? await LoadEffectiveAsync();

    private async Task<LiveKitConnection> LoadEffectiveAsync()
    {
        var row = await GetAsync();

        // The console's key wins over appsettings. Editing appsettings after a key has been saved in
        // the console therefore changes nothing, and does so silently. Said out loud, once, without
        // either value.
        var configuredKey = _config["LiveKit:ApiKey"]?.Trim();
        if (!string.IsNullOrWhiteSpace(row?.ApiKey) && !string.IsNullOrWhiteSpace(configuredKey)
            && row.ApiKey.Trim() != configuredKey
            && Interlocked.Exchange(ref _mismatchReported, 1) == 0)
            _logger.LogWarning(
                "LiveKit:ApiKey in configuration differs from the key saved in the platform console, and " +
                "the console's key is the one in use. To switch keys, save them in the super admin console " +
                "under LiveKit, and give the agent worker the same ones.");

        return new LiveKitConnection
        {
            Id = row?.Id ?? 0,
            Url = Coalesce(row?.Url, _config["LiveKit:Url"]),
            ApiKey = Coalesce(row?.ApiKey, _config["LiveKit:ApiKey"]),
            ApiSecret = Coalesce(row?.ApiSecret, _config["LiveKit:ApiSecret"]),
            DefaultVoiceId = Coalesce(row?.DefaultVoiceId, _config["LiveKit:DefaultVoiceId"]),
            Llm = Coalesce(row?.Llm, _config["LiveKit:Llm"]) ?? AgentLanguageModels.DefaultId,
            ModifiedAt = row?.ModifiedAt,
            ModifiedByUserId = row?.ModifiedByUserId,
        };
    }

    public async Task UpsertAsync(LiveKitConnection c, int? userId)
    {
        using var conn = _db.Create();
        var id = await conn.ExecuteScalarAsync<int?>("SELECT Id FROM LiveKitConnection ORDER BY Id LIMIT 1");
        var apiSecret = SecretProtector.Protect(_config, c.ApiSecret);
        var p = new { c.Url, c.ApiKey, ApiSecret = apiSecret, c.DefaultVoiceId, c.Llm, userId, id };

        if (id is null)
            await conn.ExecuteAsync(@"
                INSERT INTO LiveKitConnection (Url, ApiKey, ApiSecret, DefaultVoiceId, Llm, ModifiedAt, ModifiedByUserId)
                VALUES (@Url, @ApiKey, @ApiSecret, @DefaultVoiceId, @Llm, (now() AT TIME ZONE 'utc'), @userId)", p);
        else
            await conn.ExecuteAsync(@"
                UPDATE LiveKitConnection SET Url=@Url, ApiKey=@ApiKey, ApiSecret=COALESCE(@ApiSecret, ApiSecret),
                    DefaultVoiceId=@DefaultVoiceId, Llm=@Llm, ModifiedAt=(now() AT TIME ZONE 'utc'), ModifiedByUserId=@userId
                WHERE Id=@id", p);

        // A rotated key has to take effect at once — this is usually being saved *because* the old
        // value stopped working.
        _cache.Remove(CacheKeys.LiveKitConnection);
    }

    private static string? Coalesce(string? primary, string? fallback) =>
        string.IsNullOrWhiteSpace(primary) ? (string.IsNullOrWhiteSpace(fallback) ? null : fallback.Trim()) : primary.Trim();
}
