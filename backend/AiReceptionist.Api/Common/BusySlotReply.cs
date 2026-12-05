using System.Globalization;

namespace AiReceptionist.Api.Common;

/// <summary>What the voice agent is told when the time or day a caller wants is not free: offer
/// something else rather than just refusing.</summary>
public static class BusySlotReply
{
    /// <param name="requested">The date and time asked for.</param>
    /// <param name="wholeDay">True when no particular time was asked for and the day has nothing.</param>
    /// <param name="options">Free local start times, all on one date; empty when none were found.</param>
    /// <param name="playful">Whether this reply may carry a light-hearted remark.</param>
    /// <param name="dateField">The argument the date goes back in: "date" to book, "new_date" to move.</param>
    public static string For(DateTime requested, bool wholeDay, IReadOnlyList<DateTime> options, bool playful,
        string dateField = "date")
    {
        var en = CultureInfo.InvariantCulture;
        var asked = wholeDay
            ? requested.ToString("dddd d MMMM", en)
            : requested.ToString("HH:mm 'on' dddd d MMMM", en);

        if (options.Count == 0)
            return $"{asked} is not available, and nothing suitable is free in the week after it. Apologise " +
                   "politely and offer to take a message so someone can call them back. Nothing has been changed.";

        var day = options[0];
        var times = string.Join(" or ", options.Select(o => o.ToString("HH:mm", en)));
        var when = day.Date == requested.Date
            ? "the same day"
            : day.ToString("'on' dddd d MMMM", en);

        return $"{asked} is not available. Don't just say no: say so politely and in the same breath offer " +
               $"{times} {when}, then ask which suits. Nothing has been changed yet. Once they pick one, " +
               $"send {dateField} {day.ToString("yyyy-MM-dd", en)} with that time." +
               (playful
                   ? " This time, add one short, playful aside about how popular that slot is: cheeky but " +
                     "kind, never sarcastic and never about the caller. Skip it if they sound upset or rushed. " +
                     "Say only the words, with no description of how you say them."
                   : "");
    }
}
