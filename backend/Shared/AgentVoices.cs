namespace AiReceptionist.Shared;

/// <summary>One voice the platform offers.</summary>
/// <param name="FormerName">What this voice was called on the previous voice platform, so a tenant
/// who chose it there keeps the closest match.</param>
public record AgentVoice(string Id, string Name, string Gender, string FormerName)
{
    /// <summary>"Athena (female)" — how the voice is listed to an operator or a tenant.</summary>
    public string Label => $"{Name} ({Gender})";

    /// <summary>The name LiveKit Inference knows this voice by (<c>deepgram/aura-2</c>).</summary>
    public string TtsVoice => Name.ToLowerInvariant();
}

/// <summary>
/// The four voices this platform offers, all Deepgram Aura-2 through LiveKit Inference.
///
/// Compiled into both server applications so the super admin console and the API can never offer
/// different voices. The tenant-facing list in the web app (frontend/src/pages/Settings.jsx)
/// mirrors it and must be changed alongside.
/// </summary>
public static class AgentVoices
{
    public static readonly AgentVoice Athena = new("aura-athena", "Athena", "female", "Grace");
    public static readonly AgentVoice Thalia = new("aura-thalia", "Thalia", "female", "Ashley");
    public static readonly AgentVoice Andromeda = new("aura-andromeda", "Andromeda", "female", "Chloe");
    public static readonly AgentVoice Odysseus = new("aura-odysseus", "Odysseus", "male", "Nico");

    public static readonly IReadOnlyList<AgentVoice> All = [Athena, Thalia, Andromeda, Odysseus];

    /// <summary>The voice a tenant gets when nothing else has been chosen for them.</summary>
    public static readonly AgentVoice Default = Athena;

    /// <summary>
    /// Settles on one of the four for whatever is stored against a tenant.
    ///
    /// Matching is by name, so ids kept from earlier voice lists ("retell-Grace", "11labs-Grace")
    /// land on the voice that replaced them. Anything else no longer on offer falls back to
    /// <paramref name="fallbackId"/>, the operator's default voice.
    /// </summary>
    public static string Resolve(string? voice, string? fallbackId = null)
    {
        var text = voice?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            var match = All.FirstOrDefault(v =>
                text.Equals(v.Id, StringComparison.OrdinalIgnoreCase) ||
                Names(v, text));
            if (match is not null) return match.Id;
        }

        // The operator's default only counts if it is itself one of ours, or was one.
        return Resolve(fallbackId?.Trim(), All) ?? Default.Id;

        static bool Names(AgentVoice v, string text) =>
            text.Equals(v.Name, StringComparison.OrdinalIgnoreCase) ||
            text.Equals(v.FormerName, StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith($"-{v.Name}", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith($"-{v.FormerName}", StringComparison.OrdinalIgnoreCase);

        static string? Resolve(string? text, IReadOnlyList<AgentVoice> voices) =>
            string.IsNullOrEmpty(text)
                ? null
                : voices.FirstOrDefault(v => text.Equals(v.Id, StringComparison.OrdinalIgnoreCase) || Names(v, text))?.Id;
    }

    /// <summary>The voice for what <see cref="Resolve"/> settled on.</summary>
    public static AgentVoice Find(string? voice, string? fallbackId = null)
    {
        var id = Resolve(voice, fallbackId);
        return All.First(v => v.Id == id);
    }
}
