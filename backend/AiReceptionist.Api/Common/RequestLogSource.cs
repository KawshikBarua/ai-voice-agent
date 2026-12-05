using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiReceptionist.Api.Common;

/// <summary>Who made a request, worked out from its path, and the identifiers the path or body carry
/// that the request log is filtered by.</summary>
public static partial class RequestLogSource
{
    public const string WebApp = "WebApp";
    public const string VoiceAgent = "VoiceAgent";
    public const string SuperAdmin = "SuperAdmin";
    public const string LiveKit = "LiveKit";
    public const string Stripe = "Stripe";

    public static readonly string[] All = [WebApp, VoiceAgent, SuperAdmin, LiveKit, Stripe];

    public static string Classify(string path)
    {
        if (VoicePath().IsMatch(path)) return VoiceAgent;
        if (path.StartsWith("/api/v1/platform", StringComparison.OrdinalIgnoreCase)) return SuperAdmin;
        if (path.StartsWith("/api/v1/webhooks/livekit", StringComparison.OrdinalIgnoreCase)) return LiveKit;
        if (path.StartsWith("/api/v1/webhooks/stripe", StringComparison.OrdinalIgnoreCase)) return Stripe;
        return WebApp;
    }

    /// <summary>The organization a voice agent request is for. Those calls carry no user token; the
    /// organization is in the path (/api/v1/ai/tools/{orgId}/..., /api/v1/voice/agent/{orgId}/...).</summary>
    public static int? OrganizationFromPath(string path)
    {
        var m = VoicePath().Match(path);
        return m.Success && int.TryParse(m.Groups["org"].Value, out var id) ? id : null;
    }

    /// <summary>
    /// The phone call a voice agent request belongs to. Tool calls send it as call.call_id and the end
    /// of call report as callId (see agent/src/frontly.ts). Read from the raw body, before masking.
    /// </summary>
    public static string? CallId(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            if (JsonNode.Parse(body) is not JsonObject root) return null;
            var value = root["call"]?["call_id"] ?? root["call"]?["callId"] ?? root["callId"] ?? root["call_id"];
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return string.IsNullOrWhiteSpace(text) ? null : text.Length > 100 ? text[..100] : text;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^/api/v1/(?:ai/tools|voice/agent)/(?<org>\d+)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex VoicePath();
}
