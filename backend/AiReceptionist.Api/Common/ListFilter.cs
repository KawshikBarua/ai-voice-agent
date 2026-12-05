using System.Globalization;

namespace AiReceptionist.Api.Common;

/// <summary>
/// What a list screen narrows its rows to: free text, and a span of days on the business's own
/// calendar.
///
/// The days arrive as the business reads them (yyyy-MM-dd) and are turned here into the UTC
/// instants the rows are stored in, so "28 November" means midnight to midnight where the
/// business is, wherever the browser happens to be. <see cref="BeforeUtc"/> is exclusive: the
/// end day is included whole.
/// </summary>
public sealed record ListFilter(string? Search, DateTime? FromUtc, DateTime? BeforeUtc)
{
    /// <summary>Bounded so a caller cannot hand the database an arbitrarily long pattern to match.</summary>
    public const int MaxSearchLength = 100;

    /// <summary>The characters people type inside a phone number besides its digits.</summary>
    private const string PhonePunctuation = "+-(). ";

    public static readonly ListFilter None = new(null, null, null);

    /// <summary>The search as a LIKE pattern, its wildcards escaped; null when there is none.</summary>
    public string? Pattern => Search is null ? null : $"%{SqlUtil.EscapeLike(Search)}%";

    /// <summary>
    /// The search read as part of a phone number, as a pattern over digits only — when it is
    /// nothing but digits and phone punctuation, with at least three digits. Numbers are stored in
    /// one format and typed in many ("+1 (555) 010-0151", "555 0100151"), so they are compared
    /// digit for digit rather than as text.
    /// </summary>
    public string? PhoneDigitsPattern
    {
        get
        {
            if (Search is null || Search.Any(c => !char.IsAsciiDigit(c) && !PhonePunctuation.Contains(c))) return null;
            var digits = new string(Search.Where(char.IsAsciiDigit).ToArray());
            return digits.Length >= 3 ? $"%{digits}%" : null;
        }
    }

    public bool HasDateRange => FromUtc is not null || BeforeUtc is not null;

    /// <summary>Reads the query string's search, from and to. False, with a message for the
    /// caller, when a date is not yyyy-MM-dd or the range runs backwards.</summary>
    public static bool TryCreate(string? search, string? from, string? to, TimeZoneInfo zone,
        out ListFilter filter, out string? error)
    {
        filter = None;
        error = null;

        search = search?.Trim();
        if (search?.Length > MaxSearchLength) search = search[..MaxSearchLength];

        if (!TryParseDay(from, out var fromDay) || !TryParseDay(to, out var toDay))
        {
            error = "Dates must be written as yyyy-MM-dd.";
            return false;
        }
        if (fromDay > toDay)
        {
            error = "The start date is after the end date.";
            return false;
        }

        filter = new ListFilter(
            string.IsNullOrEmpty(search) ? null : search,
            fromDay is { } start ? StartOfDayUtc(start, zone) : null,
            toDay is { } end ? StartOfDayUtc(end.AddDays(1), zone) : null);
        return true;
    }

    private static bool TryParseDay(string? value, out DateOnly? day)
    {
        day = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            || parsed.Year is < 2000 or > 2100)
            return false;
        day = parsed;
        return true;
    }

    /// <summary>Where a day begins in the business's zone, in UTC. A zone that springs forward at
    /// midnight has no 00:00 that day; the day then begins at the first hour that exists.</summary>
    private static DateTime StartOfDayUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return TenantTime.ToUtc(local, zone);
    }
}
