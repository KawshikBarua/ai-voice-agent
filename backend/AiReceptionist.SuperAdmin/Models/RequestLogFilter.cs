namespace AiReceptionist.SuperAdmin.Models;

/// <summary>The request log page's filters, bound from the query string.</summary>
public class RequestLogFilter
{
    public int? OrgId { get; set; }
    public string? Source { get; set; }

    /// <summary>"errors" (status 400 and above) or "failures" (500 and above); empty for everything.</summary>
    public string? Outcome { get; set; }

    public string? Path { get; set; }
    public string? CallId { get; set; }

    /// <summary>UTC dates, both inclusive.</summary>
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }

    /// <summary>Paging: show entries older than this id.</summary>
    public long? Before { get; set; }
}
