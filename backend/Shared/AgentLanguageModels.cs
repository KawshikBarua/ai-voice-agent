using System.Globalization;

namespace AiReceptionist.Shared;

/// <summary>One language model the voice agent can answer calls with, by its LiveKit Inference id.</summary>
public record AgentLanguageModel(string Id, string Name, string Family)
{
    /// <summary>The day LiveKit stops serving this model: set for models LiveKit has deprecated,
    /// null for the rest.</summary>
    public DateOnly? RetiresOn { get; init; }

    /// <summary>True from the day the model is retired, when a call that asks for it would fail.</summary>
    public bool IsRetiredOn(DateOnly today) => RetiresOn is { } day && today >= day;

    /// <summary>"Gemini 3.8 Flash — google/gemini-3.8-flash", with the retirement date for a
    /// deprecated model, as the super admin console lists it.</summary>
    public string Label => RetiresOn is { } day
        ? $"{Name} — {Id} (deprecated, retires {day.ToString("d MMM yyyy", CultureInfo.InvariantCulture)})"
        : $"{Name} — {Id}";
}

/// <summary>
/// The language models LiveKit Inference serves, from LiveKit's published model list
/// (docs.livekit.io/agents/models/inference), as of 15 November 2026. Retired models are left out,
/// because a call that asks for one fails; deprecated ones are kept, with the day they retire, and
/// drop out of the console's list on that day by themselves.
///
/// The model is platform-wide and chosen only in the super admin console: it is stored with the
/// LiveKit connection, which only the platform endpoints can read or write, and the tenant app
/// neither shows nor sets it. Compiled into both server applications so the console can only offer,
/// and the API can only accept, the same list. LiveKit adds and retires models often: add new ones
/// here, and remove a retired one once no stored setting still names it.
/// </summary>
public static class AgentLanguageModels
{
    /// <summary>
    /// What the agent answers with when nothing has been chosen in the console or in LiveKit:Llm.
    /// LiveKit lists this model as <c>google/gemini-3-flash-preview</c>; the bare id is the one
    /// Frontly's calls have run on, and LiveKit bills it as the preview model.
    /// </summary>
    public const string DefaultId = "google/gemini-3-flash";

    public static readonly IReadOnlyList<AgentLanguageModel> All =
    [
        // Hosted by LiveKit itself.
        M("google/gemma-4-31b-it", "Gemma 4 31B", "Hosted by LiveKit"),

        M("google/gemini-3-flash-preview", "Gemini 3 Flash", "Google Gemini"),
        M("google/gemini-3.1-flash-lite", "Gemini 3.1 Flash Lite", "Google Gemini"),
        M("google/gemini-3.1-pro-preview", "Gemini 3.1 Pro", "Google Gemini"),
        M("google/gemini-3.5-flash", "Gemini 3.5 Flash", "Google Gemini"),
        M("google/gemini-3.5-flash-lite", "Gemini 3.5 Flash Lite", "Google Gemini"),
        M("google/gemini-3.8-flash", "Gemini 3.8 Flash", "Google Gemini"),
        M("google/gemini-4-argon", "Gemini 4 Argon", "Google Gemini"),
        M("google/gemini-4-hydrogen", "Gemini 4 Hydrogen", "Google Gemini"),
        M("google/gemini-decision-1", "Gemini Decision 1", "Google Gemini"),
        M("google/gemini-3.6-flash", "Gemini 3.6 Flash", "Google Gemini", retires: "2026-11-19"),
        M("google/gemini-3.7-flash", "Gemini 3.7 Flash", "Google Gemini", retires: "2027-01-28"),

        M("openai/chat-latest", "ChatGPT Latest", "OpenAI"),
        M("openai/gpt-5.2", "GPT-5.2", "OpenAI"),
        M("openai/gpt-5.4", "GPT-5.4", "OpenAI"),
        M("openai/gpt-5.4-mini", "GPT-5.4 mini", "OpenAI"),
        M("openai/gpt-5.5", "GPT-5.5", "OpenAI"),
        M("openai/gpt-5.6-luna", "GPT-5.6 Luna", "OpenAI"),
        M("openai/gpt-5.6-sol", "GPT-5.6 Sol", "OpenAI"),
        M("openai/gpt-5.6-terra", "GPT-5.6 Terra", "OpenAI"),
        M("openai/gpt-6-luna", "GPT-6 Luna", "OpenAI"),
        M("openai/gpt-6-luna-decisions", "GPT-6 Luna (Decisions)", "OpenAI"),
        M("openai/gpt-6-sol", "GPT-6 Sol", "OpenAI"),
        M("openai/gpt-6.1-sol", "GPT-6.1 Sol", "OpenAI"),
        M("openai/gpt-6.1-terra", "GPT-6.1 Terra", "OpenAI"),
        M("openai/gpt-oss-120b", "GPT OSS 120B", "OpenAI"),
        M("openai/gpt-5", "GPT-5", "OpenAI", retires: "2026-12-11"),
        M("openai/gpt-5-mini", "GPT-5 mini", "OpenAI", retires: "2026-12-11"),
        M("openai/gpt-5-nano", "GPT-5 nano", "OpenAI", retires: "2026-12-11"),
        // LiveKit retires the 4.1 and 4o models from OpenAI on 14 January 2027 and from Azure on
        // 14 April 2027. The agent does not pin a provider, so the earlier date is the safe one.
        M("openai/gpt-4.1", "GPT-4.1", "OpenAI", retires: "2027-01-14"),
        M("openai/gpt-4.1-mini", "GPT-4.1 mini", "OpenAI", retires: "2027-01-14"),
        M("openai/gpt-4.1-nano", "GPT-4.1 nano", "OpenAI", retires: "2027-01-14"),
        M("openai/gpt-4o", "GPT-4o", "OpenAI", retires: "2027-01-14"),
        M("openai/gpt-4o-mini", "GPT-4o mini", "OpenAI", retires: "2027-01-14"),
        M("openai/gpt-5.1", "GPT-5.1", "OpenAI", retires: "2027-04-01"),
        M("openai/gpt-5.4-nano", "GPT-5.4 nano", "OpenAI", retires: "2027-04-01"),

        M("deepseek-ai/deepseek-v4-pro", "DeepSeek-V4 Pro", "DeepSeek"),
        M("deepseek-ai/deepseek-v4.1-flash", "DeepSeek-V4.1 Flash", "DeepSeek"),

        M("moonshotai/kimi-k2.6", "Kimi K2.6", "Kimi"),

        M("meta/muse-spark-1.3", "Muse Spark 1.3", "Meta"),
        M("meta/muse-wonder-1.0", "Muse Wonder 1.0", "Meta"),

        M("microsoft/decision-1", "Microsoft Decision 1", "Microsoft AI"),

        M("xai/grok-4.20-0309-non-reasoning", "Grok 4.20", "SpaceXAI (Grok)"),
        M("xai/grok-4.20-0309-reasoning", "Grok 4.20 Reasoning", "SpaceXAI (Grok)"),
        M("xai/grok-4.20-multi-agent-0309", "Grok 4.20 Multi-Agent", "SpaceXAI (Grok)"),
        M("xai/grok-4.3", "Grok 4.3", "SpaceXAI (Grok)"),
        M("xai/grok-4.5", "Grok 4.5", "SpaceXAI (Grok)"),
        M("xai/grok-4.6", "Grok 4.6", "SpaceXAI (Grok)"),
        M("xai/grok-4.7", "Grok 4.7", "SpaceXAI (Grok)"),
    ];

    /// <summary>Today in UTC, the day the retirement dates are compared against.</summary>
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>The models that can be chosen on <paramref name="today"/>: every one LiveKit still serves.</summary>
    public static IReadOnlyList<AgentLanguageModel> Available(DateOnly today) =>
        All.Where(m => !m.IsRetiredOn(today)).ToList();

    /// <summary>The listed model with this id, ignoring case and surrounding spaces; null for any other.</summary>
    public static AgentLanguageModel? Find(string? id)
    {
        var text = id?.Trim();
        return string.IsNullOrEmpty(text)
            ? null
            : All.FirstOrDefault(m => m.Id.Equals(text, StringComparison.OrdinalIgnoreCase));
    }

    private static AgentLanguageModel M(string id, string name, string family, string? retires = null) =>
        new(id, name, family)
        {
            RetiresOn = retires is null ? null : DateOnly.ParseExact(retires, "yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
}
