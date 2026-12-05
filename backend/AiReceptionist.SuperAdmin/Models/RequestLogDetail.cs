namespace AiReceptionist.SuperAdmin.Models;

/// <summary>A whole request log entry: what came in, what went out. Secrets were masked by the API
/// before the row was written.</summary>
public class RequestLogDetail
{
    public long Id { get; set; }
    public DateTime OccurredAt { get; set; }
    public string Source { get; set; } = "";
    public int? OrganizationId { get; set; }
    public string? OrganizationName { get; set; }
    public int? UserId { get; set; }
    public string? CallId { get; set; }
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public string? QueryString { get; set; }
    public int StatusCode { get; set; }
    public int DurationMs { get; set; }
    public string? RequestHeaders { get; set; }
    public string? RequestBody { get; set; }
    public long? RequestBytes { get; set; }
    public string? ResponseBody { get; set; }
    public long? ResponseBytes { get; set; }
    public string? ClientIp { get; set; }
    public string? UserAgent { get; set; }
    public string TraceId { get; set; } = "";
    public string? Error { get; set; }
}
