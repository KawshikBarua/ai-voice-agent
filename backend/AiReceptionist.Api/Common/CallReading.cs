namespace AiReceptionist.Api.Common;

/// <summary>
/// One report of a call, as a source gave it: the voice agent's reports while the call runs and as it
/// ends, LiveKit's webhook when the caller left, or the API itself closing a call that stopped
/// reporting. All record calls through <see cref="Services.ICallRecorder"/>, and they can arrive in any
/// order, so a null here means "this source does not say" and leaves what is on record alone rather
/// than overwriting it with a guess.
/// </summary>
public sealed class CallReading
{
    /// <summary>The room the call took place in, which is unique to the call.</summary>
    public string? CallId { get; init; }

    /// <summary>The caller's number, normalized. Empty when the call carried none.</summary>
    public string FromNumber { get; init; } = "";

    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>Talk time in whole seconds — the one number minutes are billed from. See
    /// <see cref="CallDuration.Resolve"/>. While the call runs, its length so far.</summary>
    public int DurationSeconds { get; init; }

    /// <summary>How the call ended, as this platform labels it.</summary>
    public string? Status { get; init; }

    /// <summary>The call is still going: this reading puts it on record and keeps its length current,
    /// and never changes how a call that has already ended is filed.</summary>
    public bool InProgress { get; init; }

    public string? Transcript { get; init; }
    public string? RecordingUrl { get; init; }
    public string? Summary { get; init; }
}

/// <summary>The call statuses the recorder writes. Missed calls are filed by staff, not here.</summary>
public static class CallStatus
{
    /// <summary>Still on the line. Its length is the length so far, and it counts toward the minutes
    /// used, but no billing period claims it until it has ended.</summary>
    public const string InProgress = "InProgress";
    public const string Completed = "Completed";
    public const string Transferred = "Transferred";
}
