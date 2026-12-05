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

    /// <summary>The agent every call is dispatched to. Must match AGENT_NAME on the agent worker.</summary>
    private string AgentName => _config["LiveKit:AgentName"] ?? "frontly-receptionist";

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
    /// Three things have to be true for the number to ring the agent, and each is checked rather than
    /// assumed: the rule dispatches this agent (and only it), the number is on this rule, and it is on
    /// no other. A number already on some rule used to count as routed, so one assigned by hand in
    /// LiveKit's dashboard to a rule with no agent passed every sync while its calls went to an empty
    /// room.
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
            var ours = await FindRuleAsync(connection, ct);
            if (ours is not null) ours = await EnsureAgentDispatchAsync(connection, ours, ct);

            var rented = await GetRentedNumberAsync(connection, number, ct);
            if (rented is not null)
            {
                var numberId = Str(rented, "id")!;
                var onRules = RuleIdsOf(rented);
                if (ours is not null && onRules.Count == 1 && onRules.Contains(RuleId(ours)))
                    return null;

                // LiveKit refuses a second rule for the same number as a conflict, and a call cannot be
                // sent to both anyway, so the number comes off any other rule first.
                await DetachFromOtherRulesAsync(connection, numberId, keepRuleId: ours is null ? null : RuleId(ours), ct);
                var rule = await EnsureRuleServesAsync(connection, numberId, ct);

                var saved = await GetRentedNumberAsync(connection, number, ct);
                return saved is not null && RuleIdsOf(saved).Contains(RuleId(rule))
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

    /// <summary>The dispatch rules a rented number's record says it is on.</summary>
    private static HashSet<string> RuleIdsOf(JsonNode number)
    {
        var ids = Arr(number, "sip_dispatch_rule_ids").Select(n => n?.GetValue<string>()).OfType<string>().ToHashSet();
        if (Str(number, "sip_dispatch_rule_id") is { Length: > 0 } single) ids.Add(single);
        return ids;
    }

    private static string RuleId(JsonNode rule) => Str(rule, "sip_dispatch_rule_id")!;

    private static IEnumerable<string> TrunkIdsOf(JsonNode rule) =>
        Arr(rule, "trunk_ids").Select(n => n?.GetValue<string>()).OfType<string>();

    /// <summary>
    /// A field of a LiveKit reply. Its JSON names fields as the protobuf does (trunk_ids); the
    /// camel-case form (trunkIds) is accepted too, so a change in how LiveKit writes its replies
    /// cannot quietly make every rule look empty.
    /// </summary>
    private static JsonNode? Field(JsonNode? node, string snakeName)
    {
        if (node is not JsonObject obj) return null;
        if (obj.TryGetPropertyValue(snakeName, out var value) && value is not null) return value;
        var parts = snakeName.Split('_');
        var camel = parts[0] + string.Concat(parts.Skip(1).Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
        return obj.TryGetPropertyValue(camel, out var camelValue) ? camelValue : null;
    }

    private static string? Str(JsonNode? node, string snakeName) =>
        Field(node, snakeName) is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    private static JsonArray Arr(JsonNode? node, string snakeName) =>
        Field(node, snakeName) as JsonArray ?? [];

    /// <summary>The number's record if this project rents it, else null.</summary>
    private async Task<JsonNode?> GetRentedNumberAsync(LiveKitConnection connection, string number, CancellationToken ct)
    {
        var (status, body, raw) = await CallAsync(connection, NumberService, "GetPhoneNumber", new { phone_number = number }, ct);

        // A number this project does not have comes back as a 400 ("Failed to get phone number").
        if (status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) return null;
        if (status != HttpStatusCode.OK)
            throw new InvalidOperationException($"LiveKit could not look up {number} ({(int)status}): {raw}");
        return Field(body, "phone_number");
    }

    private async Task<string?> FindTrunkWithNumberAsync(LiveKitConnection connection, string number, CancellationToken ct)
    {
        var body = await RequireOkAsync(connection, SipService, "ListSIPInboundTrunk", new { }, ct);
        foreach (var trunk in Arr(body, "items"))
        {
            if (Arr(trunk, "numbers").Any(n => n?.GetValue<string>() == number))
                return Str(trunk, "sip_trunk_id");
        }
        return null;
    }

    /// <summary>This platform's dispatch rule, found by name; null before the first number is routed.</summary>
    private async Task<JsonNode?> FindRuleAsync(LiveKitConnection connection, CancellationToken ct)
    {
        var rules = await RequireOkAsync(connection, SipService, "ListSIPDispatchRule", new { }, ct);
        return Arr(rules, "items").FirstOrDefault(r => Str(r, "name") == RuleName);
    }

    /// <summary>
    /// Makes the rule dispatch exactly this platform's agent. A rule with no agent puts every call in a
    /// room nobody joins; a wrong name waits for a worker that never registers; a second agent puts two
    /// voices on one call. LiveKit's partial update cannot change the room configuration, so the rule is
    /// written back whole — as read a moment ago, under <see cref="RuleGate"/>, so nothing on it is lost.
    /// </summary>
    private async Task<JsonNode> EnsureAgentDispatchAsync(LiveKitConnection connection, JsonNode rule, CancellationToken ct)
    {
        var agents = Arr(Field(rule, "room_config"), "agents");
        if (agents.Count == 1 && Str(agents[0], "agent_name") == AgentName) return rule;

        var replacement = rule.DeepClone().AsObject();
        if (Field(replacement, "room_config") is not JsonObject roomConfig)
        {
            roomConfig = new JsonObject();
            replacement.Remove("roomConfig");
            replacement["room_config"] = roomConfig;
        }
        roomConfig.Remove("agents");
        roomConfig["agents"] = new JsonArray(new JsonObject { ["agent_name"] = AgentName });

        var updated = await RequireOkAsync(connection, SipService, "UpdateSIPDispatchRule", new
        {
            sip_dispatch_rule_id = RuleId(rule),
            replace = replacement,
        }, ct);
        _logger.LogWarning("LiveKit dispatch rule {Rule} dispatched {Agents}; it now dispatches {Agent}.",
            RuleName, agents.Count == 0 ? "no agent" : string.Join(", ", agents.Select(a => Str(a, "agent_name"))), AgentName);
        return updated ?? replacement;
    }

    /// <summary>
    /// Takes a number off every dispatch rule but ours. A rule that served only this number would be
    /// left serving every number once emptied — no trunk ids means all of them — so it is deleted
    /// instead: it could only ever have routed this one number, and routed it wrongly.
    /// </summary>
    private async Task DetachFromOtherRulesAsync(LiveKitConnection connection, string numberId, string? keepRuleId,
        CancellationToken ct)
    {
        var rules = await RequireOkAsync(connection, SipService, "ListSIPDispatchRule", new { }, ct);
        foreach (var other in Arr(rules, "items"))
        {
            if (other is null) continue;
            var otherId = RuleId(other);
            if (otherId == keepRuleId || !TrunkIdsOf(other).Contains(numberId)) continue;

            if (TrunkIdsOf(other).Count() > 1)
            {
                await RequireOkAsync(connection, SipService, "UpdateSIPDispatchRule", new
                {
                    sip_dispatch_rule_id = otherId,
                    update = new { trunk_ids = new { remove = new[] { numberId } } },
                }, ct);
                _logger.LogWarning("Took {Id} off LiveKit dispatch rule {Other} ({Name}) so it routes to {Rule}.",
                    numberId, otherId, Str(other, "name"), RuleName);
            }
            else
            {
                await RequireOkAsync(connection, SipService, "DeleteSIPDispatchRule",
                    new { sip_dispatch_rule_id = otherId }, ct);
                _logger.LogWarning("Deleted LiveKit dispatch rule {Other} ({Name}): it served only {Id}, which now " +
                    "routes to {Rule}.", otherId, Str(other, "name"), numberId, RuleName);
            }
        }
    }

    /// <summary>Puts a number's or trunk's id on the dispatch rule, creating the rule if this project
    /// has none yet, and returns the rule. Added on the server rather than written back whole, so
    /// nothing else on the rule can be overwritten by this.</summary>
    private async Task<JsonNode> EnsureRuleServesAsync(LiveKitConnection connection, string id, CancellationToken ct)
    {
        var rule = await FindRuleAsync(connection, ct);

        if (rule is null)
        {
            // Created with the id already on it: a rule with no trunk ids would take every number on
            // the project, including ones meant for something else.
            var created = await RequireOkAsync(connection, SipService, "CreateSIPDispatchRule", new
            {
                dispatch_rule = new
                {
                    name = RuleName,
                    rule = new { dispatch_rule_individual = new { room_prefix = "call-" } },
                    trunk_ids = new[] { id },
                    room_config = new { agents = new[] { new { agent_name = AgentName } } },
                },
            }, ct);
            _logger.LogInformation("Created LiveKit dispatch rule {Rule} for {Id}.", RuleName, id);
            return created!;
        }

        rule = await EnsureAgentDispatchAsync(connection, rule, ct);
        if (TrunkIdsOf(rule).Contains(id)) return rule;

        var updated = await RequireOkAsync(connection, SipService, "UpdateSIPDispatchRule", new
        {
            sip_dispatch_rule_id = RuleId(rule),
            update = new { trunk_ids = new { add = new[] { id } } },
        }, ct);
        _logger.LogInformation("Added {Id} to LiveKit dispatch rule {Rule}.", id, RuleName);
        return updated ?? rule;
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
