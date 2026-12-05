using System.Text.Json;

namespace AiReceptionist.SuperAdmin.Common;

/// <summary>Lays out a stored request or response body for reading: JSON indented, anything else as it is.</summary>
public static class LogBodyFormatter
{
    private const string CutMarker = "\n…[cut:";
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Format(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";

        // A body cut at the size limit carries a note after it; format the JSON part only.
        var cut = body.IndexOf(CutMarker, StringComparison.Ordinal);
        var content = cut >= 0 ? body[..cut] : body;
        var note = cut >= 0 ? body[cut..] : "";

        try
        {
            using var doc = JsonDocument.Parse(content);
            return JsonSerializer.Serialize(doc.RootElement, Indented) + note;
        }
        catch (JsonException)
        {
            return body;
        }
    }
}
