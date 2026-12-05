using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiReceptionist.Api.Common;

/// <summary>
/// Masks secrets in what the request log stores: passwords, tokens, API keys, signatures, push
/// subscription keys and card details. A value is masked when its field, header or query parameter
/// name says it is one of these; the name is kept so the log still shows the field was sent.
///
/// Masking is by name rather than by content because content cannot be recognised reliably: a
/// refresh token and a customer reference look alike.
/// </summary>
public static partial class LogRedactor
{
    public const string Mask = "***";

    // Matched anywhere in the name, after lower-casing and removing '-', '_' and '.'.
    private static readonly string[] SensitiveParts =
    [
        "password", "passwd", "secret", "token", "apikey", "privatekey", "authorization",
        "cookie", "signature", "cardnumber", "agentkey", "platformkey", "encsession",
    ];

    // Matched against the whole name only, because as fragments they appear in ordinary words.
    private static readonly HashSet<string> SensitiveNames =
    [
        "auth", "p256dh", "pin", "otp", "totp", "cvc", "cvv", "mfacode",
    ];

    public static bool IsSensitive(string name)
    {
        var n = name.ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(".", "");
        return SensitiveNames.Contains(n) || SensitiveParts.Any(n.Contains);
    }

    /// <summary>A body as it should be stored, given its content type. Non-text bodies are never passed
    /// here; the middleware records their type and size instead.</summary>
    public static string RedactBody(string body, string? contentType)
    {
        if (string.IsNullOrEmpty(body)) return body;
        var type = contentType?.ToLowerInvariant() ?? "";
        if (type.Contains("x-www-form-urlencoded")) return RedactPairs(body);
        if (type.Contains("json") || LooksLikeJson(body)) return RedactJson(body);
        return RedactLoose(body);
    }

    /// <summary>JSON with every sensitive property's value replaced, however deeply nested. Text that
    /// does not parse (for instance a body cut at the size limit) falls back to pattern masking.</summary>
    public static string RedactJson(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is null) return json;
            Walk(node);
            return node.ToJsonString(JsonOptions);
        }
        catch (JsonException)
        {
            return RedactLoose(json);
        }
    }

    /// <summary>"a=1&amp;password=x" style text: query strings and form posts.</summary>
    public static string RedactPairs(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var prefix = text.StartsWith('?') ? "?" : "";
        var pairs = text.TrimStart('?').Split('&');
        for (var i = 0; i < pairs.Length; i++)
        {
            var eq = pairs[i].IndexOf('=');
            if (eq <= 0) continue;
            var name = Uri.UnescapeDataString(pairs[i][..eq].Replace('+', ' '));
            if (IsSensitive(name)) pairs[i] = pairs[i][..(eq + 1)] + Mask;
        }
        return prefix + string.Join('&', pairs);
    }

    /// <summary>Headers as a JSON object, sensitive values masked.</summary>
    public static string RedactHeaders(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> headers)
    {
        var obj = new JsonObject();
        foreach (var (name, value) in headers)
            obj[name] = IsSensitive(name) ? Mask : value.ToString();
        return obj.ToJsonString(JsonOptions);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Keep non-ASCII names and addresses readable in the console rather than \u-escaped.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool LooksLikeJson(string body)
    {
        var t = body.TrimStart();
        return t.StartsWith('{') || t.StartsWith('[');
    }

    private static void Walk(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    if (IsSensitive(name)) obj[name] = Mask;
                    else if (obj[name] is { } child) Walk(child);
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                    if (child is not null) Walk(child);
                break;
        }
    }

    /// <summary>Last resort for text that is not valid JSON: masks "name": "value" and name=value
    /// pairs whose name is sensitive.</summary>
    private static string RedactLoose(string text)
    {
        text = QuotedPair().Replace(text, m => IsSensitive(m.Groups["name"].Value)
            ? $"{m.Groups["lead"].Value}\"{Mask}\"" : m.Value);
        return BarePair().Replace(text, m => IsSensitive(m.Groups["name"].Value)
            ? $"{m.Groups["name"].Value}={Mask}" : m.Value);
    }

    [GeneratedRegex("""(?<lead>"(?<name>[^"\\]{1,100})"\s*:\s*)"(?:[^"\\]|\\.)*"?""")]
    private static partial Regex QuotedPair();

    [GeneratedRegex(@"(?<![\w-])(?<name>[A-Za-z][\w.-]{0,100})=(?<value>[^&\s""']*)")]
    private static partial Regex BarePair();
}
