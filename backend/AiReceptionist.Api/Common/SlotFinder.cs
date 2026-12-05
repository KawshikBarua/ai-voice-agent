using AiReceptionist.Api.Domain;

namespace AiReceptionist.Api.Common;

/// <summary>Which start times on a day can still be booked, and which of them are closest to the
/// one a caller asked for.</summary>
public static class SlotFinder
{
    private const int StepMinutes = 30;

    /// <summary>
    /// Free local start times, earliest first. Every half hour from opening is tried, plus the
    /// moment each existing booking ends, so a job finishing at 12:45 frees 12:45 and not 13:00,
    /// plus <paramref name="alsoTry"/>: a time the caller named that is off the half hour.
    /// </summary>
    public static List<DateTime> FreeStarts(DateTime date, DayWindow window, int minutes, StaffRoster roster,
        int capacity, IReadOnlyCollection<Appointment> taken, TimeZoneInfo tz, DateTime nowLocal,
        DateTime? alsoTry = null)
    {
        var open = date.Date + window.Start;
        var close = date.Date + window.End;

        var candidates = new SortedSet<DateTime>();
        for (var local = open; local < close; local = local.AddMinutes(StepMinutes)) candidates.Add(local);
        foreach (var appointment in taken)
        {
            var end = TenantTime.ToLocal(appointment.EndAt, tz);
            // Rounded up to a whole minute: times are spoken and booked to the minute.
            var spare = end.Ticks % TimeSpan.TicksPerMinute;
            if (spare > 0) end = end.AddTicks(TimeSpan.TicksPerMinute - spare);
            if (end > open && end < close) candidates.Add(end);
        }
        if (alsoTry is { } extra && extra.Date == date.Date) candidates.Add(extra);

        var free = new List<DateTime>();
        foreach (var local in candidates)
        {
            var localEnd = local.AddMinutes(minutes);
            if (local < open || localEnd > close || local <= nowLocal || tz.IsInvalidTime(local)) continue;

            var start = TenantTime.ToUtc(local, tz);
            var end = start.AddMinutes(minutes);
            var overlapping = taken.Where(a => a.StartAt < end && a.EndAt > start).ToList();
            var places = roster.Enabled
                ? StaffRoster.FreeCount(roster.OnDuty(local, localEnd), overlapping)
                : capacity - overlapping.Count;
            if (places > 0) free.Add(local);
        }
        return free;
    }

    /// <summary>The free times closest to the one asked for, in clock order. A later time wins a
    /// tie with an equally distant earlier one.</summary>
    public static List<DateTime> Nearest(IEnumerable<DateTime> free, DateTime requested, int count = 2) =>
        free.Where(s => s != requested)
            .OrderBy(s => (s - requested).Duration())
            .ThenBy(s => s < requested)
            .Take(count)
            .Order()
            .ToList();
}
