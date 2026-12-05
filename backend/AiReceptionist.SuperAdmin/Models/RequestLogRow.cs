namespace AiReceptionist.SuperAdmin.Models;

/// <summary>One line of the request log list.</summary>
public class RequestLogRow
{
    public long Id { get; set; }
    public DateTime OccurredAt { get; set; }
    public string Source { get; set; } = "";
    public int? OrganizationId { get; set; }
    public string? OrganizationName { get; set; }
    public string? CallId { get; set; }
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public int StatusCode { get; set; }
    public int DurationMs { get; set; }
}
