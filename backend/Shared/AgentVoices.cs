namespace AiReceptionist.Shared;

/// <summary>One voice the platform offers.</summary>
/// <param name="Id">What is stored against a tenant.</param>
/// <param name="Name">The Gemini voice name, which is also what tenants see.</param>
/// <param name="DeepgramVoice">The Deepgram Aura-2 voice that stands in for this one when
/// LiveKit:Tts is <c>deepgram/aura-2</c>, so the setting can be switched back without anyone
/// choosing their voice again.</param>
public record AgentVoice(string Id, string Name, string Gender, string Style, string DeepgramVoice)
{
    /// <summary>"Kore (female)" — how the voice is listed to an operator or a tenant.</summary>
    public string Label => $"{Name} ({Gender})";

    /// <summary>The Cartesia voice that stands in for this one when the agent speaks with
    /// <c>cartesia/sonic-3</c>.</summary>
    public string? CartesiaVoiceId { get; init; }

    /// <summary>Earlier ids and names that now mean this voice: the Deepgram voices this list
    /// replaced, and the names from the voice platform before that. "retell-Grace" and
    /// "11labs-Grace" match through "grace".</summary>
    public IReadOnlyList<string> FormerNames { get; init; } = [];

    /// <summary>What to send the agent as the voice for <paramref name="ttsModel"/>: Gemini knows
    /// its voices by name, Cartesia by id, Deepgram by its own lower-case names.</summary>
    public string VoiceFor(string? ttsModel)
    {
        var model = ttsModel?.Trim() ?? "";
        if (model.StartsWith("google/", StringComparison.OrdinalIgnoreCase)) return Name;
        if (model.StartsWith("cartesia/", StringComparison.OrdinalIgnoreCase) && CartesiaVoiceId is not null)
            return CartesiaVoiceId;
        return DeepgramVoice;
    }
}

/// <summary>
/// The four voices this platform offers through LiveKit Inference: two female and two male Gemini
/// 3.8 TTS studio voices chosen for a business phone line, each with a Deepgram Aura-2 and a
/// Cartesia counterpart of the same gender, so changing LiveKit:Tts moves every tenant at once.
///
/// Compiled into both server applications so the super admin console and the API can never offer
/// different voices. The tenant-facing list in the web app (frontend/src/pages/Settings.jsx)
/// mirrors it and must be changed alongside.
/// </summary>
public static class AgentVoices
{
    // Cartesia counterparts are the voices Cartesia recommends for voice agents (Katie, Jacqueline,
    // Jameson); the two male voices share Jameson. agent/src/models.ts holds a fallback table.
    public static readonly AgentVoice Kore = new("kore", "Kore", "female", "firm, clear and professional", "athena")
    {
        CartesiaVoiceId = "f786b574-daa5-4673-aa0c-cbe3e8534c02",
        FormerNames = ["aura-athena", "athena", "grace"],
    };
    public static readonly AgentVoice Sulafat = new("sulafat", "Sulafat", "female", "warm and friendly", "thalia")
    {
        CartesiaVoiceId = "9626c31c-bec5-4cca-baa8-f8ba9e84c8bc",
        FormerNames = ["aura-thalia", "thalia", "ashley", "aura-andromeda", "andromeda", "chloe"],
    };
    public static readonly AgentVoice Charon = new("charon", "Charon", "male", "calm and informative", "odysseus")
    {
        CartesiaVoiceId = "a5136bf9-224c-4d76-b823-52bd5efcffcc",
        FormerNames = ["aura-odysseus", "odysseus", "nico"],
    };
    public static readonly AgentVoice Achird = new("achird", "Achird", "male", "friendly and approachable", "apollo")
    {
        CartesiaVoiceId = "a5136bf9-224c-4d76-b823-52bd5efcffcc",
        FormerNames = ["aura-apollo", "apollo"],
    };

    public static readonly IReadOnlyList<AgentVoice> All = [Kore, Sulafat, Charon, Achird];

    /// <summary>The voice a tenant gets when nothing else has been chosen for them.</summary>
    public static readonly AgentVoice Default = Kore;

    /// <summary>
    /// Settles on one of the four for whatever is stored against a tenant.
    ///
    /// Ids and names from earlier voice lists ("aura-athena", "retell-Grace") land on the voice
    /// that replaced them. Anything else no longer on offer falls back to
    /// <paramref name="fallbackId"/>, the operator's default voice.
    /// </summary>
    public static string Resolve(string? voice, string? fallbackId = null) =>
        Match(voice)?.Id ?? Match(fallbackId)?.Id ?? Default.Id;

    /// <summary>The voice for what <see cref="Resolve"/> settled on.</summary>
    public static AgentVoice Find(string? voice, string? fallbackId = null)
    {
        var id = Resolve(voice, fallbackId);
        return All.First(v => v.Id == id);
    }

    private static AgentVoice? Match(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return All.FirstOrDefault(v => Names(v).Any(name =>
            text.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith($"-{name}", StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> Names(AgentVoice v) => [v.Id, v.Name, .. v.FormerNames];
}
