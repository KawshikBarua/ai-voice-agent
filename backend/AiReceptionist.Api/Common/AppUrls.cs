namespace AiReceptionist.Api.Common;

/// <summary>Where the web app lives and what it is called, for links and names in outgoing email.</summary>
public static class AppUrls
{
    /// <summary>App:BaseUrl, else the Stripe return address, else the first allowed CORS origin —
    /// the same fallback Stripe's links use, so a deployment that set either needs nothing new.</summary>
    public static string BaseUrl(IConfiguration config) =>
        FirstNonBlank(
            config["App:BaseUrl"],
            config["Stripe:AppBaseUrl"],
            config.GetSection("Cors:AllowedOrigins").Get<string[]>()?.FirstOrDefault(),
            "http://localhost:5173")!.Trim().TrimEnd('/');

    public static string BrandName(IConfiguration config) =>
        FirstNonBlank(config["App:Name"], "Frontly")!.Trim();

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
