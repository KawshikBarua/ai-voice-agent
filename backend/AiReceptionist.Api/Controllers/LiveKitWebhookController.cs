using System.Text.Json;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.Api.Controllers;

/// <summary>
/// The net under the agent's end-of-call report. The agent reports a call as it ends, but a worker can
/// crash or be restarted mid-call, and until a call is on record its minutes do not exist. LiveKit tells
/// this endpoint when a phone caller leaves whatever became of the agent, so the call is on record and
/// billed either way. If the report arrives too, it adds the transcript and summary to the same row.
///
/// Set in LiveKit Cloud → Settings → Webhooks, pointing at /api/v1/webhooks/livekit.
/// </summary>
[ApiController]
[Route("api/v1/webhooks/livekit")]
[AllowAnonymous]
public class LiveKitWebhookController : ControllerBase
{
    private readonly ICallRecorder _recorder;
    private readonly ILiveKitConnectionRepository _connection;
    private readonly ISettingsRepository _settings;
    private readonly ICallEntitlementService _entitlement;
    private readonly ILogger<LiveKitWebhookController> _logger;

    public LiveKitWebhookController(ICallRecorder recorder, ILiveKitConnectionRepository connection,
        ISettingsRepository settings, ICallEntitlementService entitlement,
        ILogger<LiveKitWebhookController> logger)
    {
        _recorder = recorder;
        _connection = connection;
        _settings = settings;
        _entitlement = entitlement;
        _logger = logger;
    }

    [HttpPost]
    public async Task<IActionResult> Receive()
    {
        using var reader = new StreamReader(Request.Body);
        var raw = await reader.ReadToEndAsync();

        var connection = await _connection.GetEffectiveAsync();
        var token = Request.Headers.Authorization.ToString();
        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..];

        if (!LiveKitToken.VerifyWebhook(connection.ApiKey, connection.ApiSecret, token, raw))
        {
            // Loud: a rejection is invisible from the outside, and every genuine delivery rejected
            // here is a safety net with a hole in it.
            _logger.LogWarning("Rejected LiveKit webhook: signature did not verify, body {Length} bytes. If " +
                               "genuine deliveries are being rejected, the stored API key or secret is wrong.", raw.Length);
            return Unauthorized();
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (GetString(root, "event") != "participant_left" ||
            !root.TryGetProperty("participant", out var participant) ||
            !participant.TryGetProperty("attributes", out var attributes))
            return Ok();

        // Only a phone caller carries the number it dialled, which is what says whose call this is.
        var dialed = PhoneUtil.FromNetwork(GetString(attributes, "sip.trunkPhoneNumber"));
        var room = root.TryGetProperty("room", out var r) ? GetString(r, "name") : null;
        if (dialed is null || room is null) return Ok();

        var orgId = await _settings.FindOrganizationByPhoneNumberAsync(dialed, excludeOrgId: 0);
        if (orgId is null)
        {
            _logger.LogWarning("LiveKit reported a call to {Number}, but no organization has that number.", dialed);
            return Ok();
        }

        // A call the agent refused or never served is not a call the tenant used. The agent only
        // reports the calls it answers, and this must not bill the rest.
        var agent = await _settings.GetAgentConfigAsync(orgId.Value);
        var entitlement = await _entitlement.EvaluateAsync(orgId.Value);
        if (string.IsNullOrWhiteSpace(agent?.AgentId) || !entitlement.IsAllowed)
        {
            _logger.LogInformation("Not recording call {Room} for org {OrgId}: its agent is not taking calls.", room, orgId);
            return Ok();
        }

        var joinedAt = GetLong(participant, "joinedAt");
        var leftAt = GetLong(root, "createdAt");
        await _recorder.RecordAsync(orgId.Value, new CallReading
        {
            CallId = room,
            FromNumber = PhoneUtil.Normalize(GetString(attributes, "sip.phoneNumber")),
            StartedAtUtc = joinedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(joinedAt).UtcDateTime : DateTime.UtcNow,
            DurationSeconds = CallDuration.Resolve(joinedAt * 1000, leftAt * 1000),
        });

        return Ok();
    }

    private static string? GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>LiveKit's JSON writes 64-bit numbers as strings. Either form is taken.</summary>
    private static long GetLong(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var number)) return number;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var text) ? text : 0;
    }
}
