using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiReceptionist.Api.Common;

/// <summary>
/// Mints LiveKit access tokens: HS256 JWTs signed with the project's API secret. Written out by hand
/// because LiveKit publishes no .NET server SDK, and the format is a handful of claims.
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
        var claims = new Dictionary<string, object>
        {
            ["iss"] = apiKey,
            ["sub"] = identity,
            ["name"] = displayName,
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(lifetime).ToUnixTimeSeconds(),
            ["video"] = new { room, roomJoin = true, canPublish = true, canSubscribe = true, canPublishData = true },
            ["roomConfig"] = new { agents = new[] { new { agentName, metadata = agentMetadata } } },
        };

        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret));
        var signature = Base64Url(hmac.ComputeHash(Encoding.ASCII.GetBytes($"{header}.{payload}")));
        return $"{header}.{payload}.{signature}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
