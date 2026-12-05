namespace AiReceptionist.Api.Common;

/// <summary>The "RequestLogging" section of appsettings.</summary>
public class RequestLoggingOptions
{
    public const string Section = "RequestLogging";

    public bool Enabled { get; set; } = true;

    /// <summary>Rows older than this are deleted by the hourly cleanup.</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>How much of each request and response body is kept. Longer bodies are cut and marked.</summary>
    public int MaxBodyBytes { get; set; } = 32_768;

    /// <summary>Entries waiting to be written. When the database falls this far behind, new entries are
    /// dropped (and counted) rather than slowing requests down.</summary>
    public int QueueCapacity { get; set; } = 10_000;

    /// <summary>Path prefixes not logged at all. The health check is polled every few seconds and says nothing.</summary>
    public string[] ExcludedPaths { get; set; } = ["/health"];
}
