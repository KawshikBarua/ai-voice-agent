using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiReceptionist.Api.Common;

/// <summary>
/// Mints and checks LiveKit access tokens: HS256 JWTs signed with the project's API secret. Written
/// out by hand because LiveKit publishes no .NET server SDK, and the format is a handful of claims.
/// </summary>
public static class LiveKitToken
{
    /// <summary>
    /// A token that lets one participant join <paramref name="room"/> with a microphone, and that has
    /// LiveKit dispatch the named agent into the room as it is created. The agent receives
    /// <paramref name="agentMetadata"/> as its job metadata, which is how it learns which tenant it
    /// is answering for.
    /// </summary>
    public static string ForRoomWithAgent(string apiKey, string apiSecret, string room, string identity,
        string displayName, TimeSpan lifetime, string agentName, string agentMetadata)
    {
        var now = DateTimeOffset.UtcNow;
        return Sign(apiSecret, new Dictionary<string, object>
        {
            ["iss"] = apiKey,
            ["sub"] = identity,
            ["name"] = displayName,
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(lifetime).ToUnixTimeSeconds(),
            ["video"] = new { room, roomJoin = true, canPublish = true, canSubscribe = true, canPublishData = true },
            ["roomConfig"] = new { agents = new[] { new { agentName, metadata = agentMetadata } } },
        });
    }

    /// <summary>A short-lived token for LiveKit's telephony API: numbers, trunks, dispatch rules.</summary>
    public static string ForSipAdmin(string apiKey, string apiSecret)
    {
        var now = DateTimeOffset.UtcNow;
        return Sign(apiSecret, new Dictionary<string, object>
        {
            ["iss"] = apiKey,
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
            ["sip"] = new { admin = true },
        });
    }

    /// <summary>
    /// Whether a webhook really came from this LiveKit project. LiveKit sends a token in the
    /// Authorization header, signed with the API secret, whose <c>sha256</c> claim is the hash of the
    /// exact body delivered. False whenever the secret, signature, issuer, expiry or hash is off.
    /// </summary>
    public static bool VerifyWebhook(string? apiKey, string? apiSecret, string? token, string body)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret) || string.IsNullOrWhiteSpace(token))
            return false;

        var parts = token.Split('.');
        if (parts.Length != 3) return false;

        try
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret));
            var expected = hmac.ComputeHash(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
            if (!CryptographicOperations.FixedTimeEquals(expected, FromBase64Url(parts[2])))
                return false;

            using var claims = JsonDocument.Parse(FromBase64Url(parts[1]));
            var root = claims.RootElement;
            if (!root.TryGetProperty("iss", out var iss) || iss.GetString() != apiKey) return false;

            // The clock is given a minute's slack: a late delivery is not a forged one.
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (root.TryGetProperty("exp", out var exp) && exp.GetInt64() + 60 < now) return false;

            var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
            return root.TryGetProperty("sha256", out var sha) && sha.GetString() == hash;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string Sign(string apiSecret, Dictionary<string, object> claims)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret));
        var signature = Base64Url(hmac.ComputeHash(Encoding.ASCII.GetBytes($"{header}.{payload}")));
        return $"{header}.{payload}.{signature}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }
}
