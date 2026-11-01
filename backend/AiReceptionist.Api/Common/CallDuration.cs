namespace AiReceptionist.Api.Common;

/// <summary>
/// How long a call lasted, in seconds — the one number every AI minute is billed from. Zero seconds
/// is zero minutes, so clocks that make no sense are reported as zero here and logged by whoever
/// records the call, rather than becoming a negative length that credits the customer minutes.
///
/// Shared by the agent's report and the LiveKit webhook deliberately: a call counted one way when it
/// arrives and another way when it is reconciled is a customer whose bill changes for no reason they
/// can see.
/// </summary>
public static class CallDuration
{
    /// <summary>Whole seconds between two clocks in milliseconds, or 0 when they say nothing.</summary>
    public static int Resolve(long startTimestampMs, long endTimestampMs) =>
        startTimestampMs > 0 && endTimestampMs > startTimestampMs
            ? (int)((endTimestampMs - startTimestampMs) / 1000)
            : 0;
}
