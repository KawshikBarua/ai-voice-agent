namespace AiReceptionist.Api.Common;

/// <summary>
/// One finished call, as a source reported it: the voice agent's end-of-call report, or LiveKit's
/// webhook when the caller left. Both record calls through <see cref="Services.ICallRecorder"/>,
/// and either can arrive first, so a null here means "this source does not say" and leaves what is
/// on record alone rather than overwriting it with a guess.
/// </summary>
public sealed class CallReading
{
    /// <summary>The room the call took place in, which is unique to the call.</summary>
    public string? CallId { get; init; }

    /// <summary>The caller's number, normalized. Empty when the call carried none.</summary>
    public string FromNumber { get; init; } = "";

    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>Talk time in whole seconds — the one number minutes are billed from. See
    /// <see cref="CallDuration.Resolve"/>.</summary>
    public int DurationSeconds { get; init; }

    /// <summary>How the call ended, as this platform labels it.</summary>
    public string? Status { get; init; }

    public string? Transcript { get; init; }
    public string? RecordingUrl { get; init; }
    public string? Summary { get; init; }
}
