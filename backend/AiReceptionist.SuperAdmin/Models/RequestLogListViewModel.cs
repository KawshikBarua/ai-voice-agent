namespace AiReceptionist.SuperAdmin.Models;

public class RequestLogListViewModel
{
    public RequestLogFilter Filter { get; set; } = new();
    public IReadOnlyList<RequestLogRow> Rows { get; set; } = [];
    public IReadOnlyList<OrganizationOption> Organizations { get; set; } = [];

    /// <summary>Set when there are older entries than the ones shown.</summary>
    public long? NextBefore { get; set; }

    public static readonly string[] Sources = ["WebApp", "VoiceAgent", "SuperAdmin", "LiveKit", "Stripe"];

    public static string SourceLabel(string source) => source switch
    {
        "WebApp" => "Web app",
        "VoiceAgent" => "Voice agent",
        "SuperAdmin" => "Super admin",
        _ => source,
    };

    public static string StatusChip(int status) => status switch
    {
        >= 500 => "chip danger",
        >= 400 => "chip warn",
        >= 200 and < 300 => "chip ok",
        _ => "chip",
    };

    /// <summary>The current filters as route values, for links that keep them (paging, opening an entry).</summary>
    public Dictionary<string, string> RouteValues(long? before = null)
    {
        var values = new Dictionary<string, string>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) values[key] = value;
        }
        Add("orgId", Filter.OrgId?.ToString());
        Add("source", Filter.Source);
        Add("outcome", Filter.Outcome);
        Add("path", Filter.Path);
        Add("callId", Filter.CallId);
        Add("from", Filter.From?.ToString("yyyy-MM-dd"));
        Add("to", Filter.To?.ToString("yyyy-MM-dd"));
        Add("before", before?.ToString());
        return values;
    }

    public bool IsFiltered =>
        Filter.OrgId is not null || !string.IsNullOrWhiteSpace(Filter.Source) || !string.IsNullOrWhiteSpace(Filter.Outcome)
        || !string.IsNullOrWhiteSpace(Filter.Path) || !string.IsNullOrWhiteSpace(Filter.CallId)
        || Filter.From is not null || Filter.To is not null;
}
