namespace AiReceptionist.Api.Middleware;

/// <summary>Browser hardening headers, on API responses and on the SPA when this app serves it.</summary>
public class SecurityHeadersMiddleware
{
    // Google Fonts are the only third-party assets the dashboard loads. Call recordings play
    // from whatever https storage holds them.
    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; " +
        "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
        "font-src 'self' data: https://fonts.gstatic.com; img-src 'self' data: blob:; " +
        "media-src 'self' blob: https:; connect-src 'self'; object-src 'none'; " +
        "base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";

        // Swagger UI (Development only) relies on inline script.
        if (!context.Request.Path.StartsWithSegments("/swagger"))
            headers.ContentSecurityPolicy = ContentSecurityPolicy;

        return _next(context);
    }
}
