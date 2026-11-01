using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;

namespace AiReceptionist.Api.Services;

public class AgentSyncResult
{
    public bool Success { get; set; }
    public string? AgentId { get; set; }
    public string? PhoneNumber { get; set; }

    /// <summary>Set when the agent is connected but its phone number could not be routed to it. The
    /// agent still takes test calls, so this never fails the sync.</summary>
    public string? PhoneWarning { get; set; }

    public string? Error { get; set; }
    public DateTime? SyncedAt { get; set; }
}

public interface ILiveKitService
{
    Task<bool> IsConfiguredAsync();

    /// <summary>
    /// Connects one tenant's agent, or re-checks one that is connected. Nothing about a tenant is
    /// stored on LiveKit: the agent reads the whole call from this API as each one starts, so there is
    /// no remote copy to push. What this does is prove the LiveKit credentials work and this tenant's
    /// call can be built, mark the tenant connected, and route its phone number to the agent.
    /// </summary>
    Task<AgentSyncResult> SyncAgentAsync(int orgId, CancellationToken ct = default);
}

/// <summary>
/// The platform's side of LiveKit telephony: one dispatch rule serves every tenant's number and puts
/// each call in a room of its own with the agent, which finds the tenant by the number dialled.
/// </summary>
public class LiveKitService : ILiveKitService
{
    private const string RuleName = "frontly-receptionist";
    private const string SipService = "livekit.SIP";
    private const string NumberService = "livekit.PhoneNumberService";

    /// <summary>Every tenant's number hangs off one rule, so changes to it go one at a time.</summary>
    private static readonly SemaphoreSlim RuleGate = new(1, 1);

    private readonly HttpClient _http;
    private readonly ILiveKitConnectionRepository _connection;
    private readonly ISettingsRepository _settings;
    private readonly IPromptBuilderService _prompts;
    private readonly IConfiguration _config;
    private readonly ILogger<LiveKitService> _logger;

    public LiveKitService(HttpClient http, ILiveKitConnectionRepository connection, ISettingsRepository settings,
        IPromptBuilderService prompts, IConfiguration config, ILogger<LiveKitService> logger)
    {
        _http = http;
        _connection = connection;
        _settings = settings;
        _prompts = prompts;
        _config = config;
        _logger = logger;
    }

    public async Task<bool> IsConfiguredAsync() => (await _connection.GetEffectiveAsync()).IsConfigured;

    public async Task<AgentSyncResult> SyncAgentAsync(int orgId, CancellationToken ct = default)
    {
        var connection = await _connection.GetEffectiveAsync();
        if (!connection.IsConfigured)
            return new AgentSyncResult { Error = "LiveKit is not connected. Set the project URL, API key and API secret on the LiveKit screen." };

        var org = await _settings.GetOrganizationAsync(orgId);
        if (org is null) return new AgentSyncResult { Error = "Organization not found." };

        try
        {
            // Asked first, so a wrong key is reported as that and the tenant is not marked connected.
            await RequireOkAsync(connection, SipService, "ListSIPDispatchRule", new { }, ct);

            // Built and thrown away: a tenant whose call cannot be built should fail here, in front
            // of the operator, rather than on a caller.
            await _prompts.BuildAgentPromptAsync(orgId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "LiveKit sync failed for org {OrgId}", orgId);
            return new AgentSyncResult { Error = ex.Message };
        }

        var agent = await _settings.GetAgentConfigAsync(orgId) ?? new AgentConfig { OrganizationId = orgId };

        // Only fill in a greeting the tenant never set — a custom one must reach callers exactly as
        // written.
        if (string.IsNullOrWhiteSpace(agent.Greeting))
            agent.Greeting = GreetingBuilder.For(org.Name);

        agent.AgentId ??= $"frontly-org-{orgId}";
        agent.LastSyncedAt = DateTime.UtcNow;
        await _settings.UpsertAgentConfigAsync(agent);

        // Deliberately non-fatal: the agent is connected and takes test calls even when the number
        // cannot be routed, so a telephony problem must not undo the sync.
        string? phoneWarning = null;
        var number = PhoneUtil.ToE164(agent.PhoneNumber);
        if (number is not null)
        {
            try
            {
                phoneWarning = await RouteNumberAsync(connection, number, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not route {Number} for org {OrgId}", number, orgId);
                phoneWarning = $"The phone number could not be routed to the agent: {ex.Message}";
            }
        }

        _logger.LogInformation("LiveKit agent {AgentId} synced for org {OrgId}.", agent.AgentId, orgId);
        return new AgentSyncResult
        {
            Success = true,
            AgentId = agent.AgentId,
            PhoneNumber = agent.PhoneNumber,
            PhoneWarning = phoneWarning,
            SyncedAt = agent.LastSyncedAt,
        };
    }

    /// <summary>
    /// Sends a number to the dispatch rule: a number rented from LiveKit, or one on a carrier's SIP
    /// trunk. Returns what the operator needs to do when it did not work, else null.
    ///
    /// LiveKit's dashboard links a rented number by listing its id among the rule's trunk ids, so this
    /// does the same, and only believes the number's own record afterwards: LiveKit's UpdatePhoneNumber
    /// refused the documented field outright and answered 200 to the plural one without changing
    /// anything.
    /// </summary>
    private async Task<string?> RouteNumberAsync(LiveKitConnection connection, string number, CancellationToken ct)
    {
        await RuleGate.WaitAsync(ct);
        try
        {
            var rented = await GetRentedNumberAsync(connection, number, ct);
            if (rented is not null)
            {
                if (HasRule(rented)) return null;

                await EnsureRuleServesAsync(connection, rented["id"]!.GetValue<string>(), ct);

                var saved = await GetRentedNumberAsync(connection, number, ct);
                return saved is not null && HasRule(saved)
                    ? null
                    : $"{number} is not routed to the agent. In LiveKit Cloud → Telephony → Phone Numbers, open " +
                      $"the number's menu → Assign dispatch rule → {RuleName}.";
            }

            var trunkId = await FindTrunkWithNumberAsync(connection, number, ct);
            if (trunkId is null)
                return $"{number} is not on this LiveKit project. Rent it under Telephony → Phone Numbers, or " +
                       "add it to an inbound SIP trunk, then Re-sync.";

            await EnsureRuleServesAsync(connection, trunkId, ct);
            return null;
        }
        finally
        {
            RuleGate.Release();
        }
    }

    private static bool HasRule(JsonNode number) =>
        number["sip_dispatch_rule_ids"]?.AsArray().Count > 0 ||
        !string.IsNullOrEmpty(number["sip_dispatch_rule_id"]?.GetValue<string>());

    /// <summary>The number's record if this project rents it, else null.</summary>
    private async Task<JsonNode?> GetRentedNumberAsync(LiveKitConnection connection, string number, CancellationToken ct)
    {
        var (status, body, raw) = await CallAsync(connection, NumberService, "GetPhoneNumber", new { phone_number = number }, ct);

        // A number this project does not have comes back as a 400 ("Failed to get phone number").
        if (status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) return null;
        if (status != HttpStatusCode.OK)
            throw new InvalidOperationException($"LiveKit could not look up {number} ({(int)status}): {raw}");
        return body?["phone_number"];
    }

    private async Task<string?> FindTrunkWithNumberAsync(LiveKitConnection connection, string number, CancellationToken ct)
    {
        var body = await RequireOkAsync(connection, SipService, "ListSIPInboundTrunk", new { }, ct);
        foreach (var trunk in body?["items"]?.AsArray() ?? [])
        {
            if (trunk?["numbers"]?.AsArray().Any(n => n?.GetValue<string>() == number) == true)
                return trunk["sip_trunk_id"]?.GetValue<string>();
        }
        return null;
    }

    /// <summary>Puts a number's or trunk's id on the dispatch rule, creating the rule if this project
    /// has none yet. Added on the server rather than written back whole, so nothing else on the rule
    /// can be overwritten by this.</summary>
    private async Task EnsureRuleServesAsync(LiveKitConnection connection, string id, CancellationToken ct)
    {
        var rules = await RequireOkAsync(connection, SipService, "ListSIPDispatchRule", new { }, ct);
        var rule = rules?["items"]?.AsArray().FirstOrDefault(r => r?["name"]?.GetValue<string>() == RuleName);

        if (rule is null)
        {
            var agentName = _config["LiveKit:AgentName"] ?? "frontly-receptionist";
            await RequireOkAsync(connection, SipService, "CreateSIPDispatchRule", new
            {
                dispatch_rule = new
                {
                    name = RuleName,
                    rule = new { dispatch_rule_individual = new { room_prefix = "call-" } },
                    trunk_ids = new[] { id },
                    room_config = new { agents = new[] { new { agent_name = agentName } } },
                },
            }, ct);
            _logger.LogInformation("Created LiveKit dispatch rule {Rule} for {Id}.", RuleName, id);
            return;
        }

        if (rule["trunk_ids"]?.AsArray().Any(t => t?.GetValue<string>() == id) == true) return;

        await RequireOkAsync(connection, SipService, "UpdateSIPDispatchRule", new
        {
            sip_dispatch_rule_id = rule["sip_dispatch_rule_id"]!.GetValue<string>(),
            update = new { trunk_ids = new { add = new[] { id } } },
        }, ct);
        _logger.LogInformation("Added {Id} to LiveKit dispatch rule {Rule}.", id, RuleName);
    }

    private async Task<JsonNode?> RequireOkAsync(LiveKitConnection connection, string service, string method,
        object body, CancellationToken ct)
    {
        var (status, parsed, raw) = await CallAsync(connection, service, method, body, ct);
        return status switch
        {
            HttpStatusCode.OK => parsed,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => throw new InvalidOperationException(
                "LiveKit refused these credentials. Check the API key and secret on the LiveKit screen."),
            _ => throw new InvalidOperationException($"LiveKit answered {method} with {(int)status}: {raw}"),
        };
    }

    /// <summary>One call to LiveKit's telephony API, which the platform has no .NET SDK for.</summary>
    private async Task<(HttpStatusCode Status, JsonNode? Body, string Raw)> CallAsync(LiveKitConnection connection,
        string service, string method, object body, CancellationToken ct)
    {
        var host = connection.Url!.Trim().TrimEnd('/');
        if (host.StartsWith("ws", StringComparison.OrdinalIgnoreCase)) host = "http" + host[2..];

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{host}/twirp/{service}/{method}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            LiveKitToken.ForSipAdmin(connection.ApiKey!, connection.ApiSecret!));

        using var response = await _http.SendAsync(request, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);
        return (response.StatusCode, response.IsSuccessStatusCode ? JsonNode.Parse(raw) : null, raw);
    }
}
