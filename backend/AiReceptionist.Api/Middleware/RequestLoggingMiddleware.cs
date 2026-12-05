using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services.Interface;
using Microsoft.Extensions.Options;

namespace AiReceptionist.Api.Middleware;

/// <summary>
/// Records every API request and its response in ApiRequestLogs, secrets masked.
///
/// It sits just inside PayloadEncryptionMiddleware, so it sees the web app's request after decryption
/// and the response before encryption: the log holds what the API actually received and answered. It
/// sits outside authentication so a refused request (401) is logged as well; the user and organization
/// are read from the token after the request has run.
///
/// The request body is read in place and rewound, never replaced, so LiveKit's and Stripe's signature
/// checks still see the exact bytes that were sent. Writing to the database happens on a background
/// writer: a request only pays for copying its own bodies.
/// </summary>
public class RequestLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IRequestLogQueue _queue;
    private readonly RequestLoggingOptions _options;
    private readonly ILogger<RequestLoggingMiddleware> _logger;

    public RequestLoggingMiddleware(RequestDelegate next, IRequestLogQueue queue,
        IOptions<RequestLoggingOptions> options, ILogger<RequestLoggingMiddleware> logger)
    {
        _next = next;
        _queue = queue;
        _options = options.Value;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        if (!_options.Enabled || IsExcluded(path))
        {
            await _next(context);
            return;
        }

        var occurredAt = DateTime.UtcNow;
        var started = Stopwatch.GetTimestamp();
        var request = context.Request;

        // Copied now: once the request has run, its headers and body may no longer be readable.
        var requestHeaders = LogRedactor.RedactHeaders(request.Headers);
        var (rawRequestBody, requestBytes, requestCut) = await ReadRequestBodyAsync(request);

        var originalBody = context.Response.Body;
        using var capture = new CaptureStream(originalBody, _options.MaxBodyBytes);
        context.Response.Body = capture;

        Exception? failure = null;
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            context.Response.Body = originalBody;
            try
            {
                var entry = Build(context, path, occurredAt, started, requestHeaders, rawRequestBody,
                    requestBytes, requestCut, capture, failure);
                _queue.TryEnqueue(entry);
            }
            catch (Exception ex)
            {
                // Logging must never turn a good response into a failed one.
                _logger.LogWarning(ex, "Could not record request {Method} {Path} in the request log.",
                    request.Method, path);
            }
        }
    }

    private ApiRequestLog Build(HttpContext context, string path, DateTime occurredAt, long started,
        string requestHeaders, string? rawRequestBody, long? requestBytes, bool requestCut, CaptureStream capture,
        Exception? failure)
    {
        var request = context.Request;
        var response = context.Response;
        var source = RequestLogSource.Classify(path);

        // ExceptionMiddleware, further out, turns an exception into a 500 after this point.
        var status = failure is not null && !response.HasStarted ? StatusCodes.Status500InternalServerError : response.StatusCode;

        return new ApiRequestLog
        {
            OccurredAt = occurredAt,
            Source = source,
            OrganizationId = ClaimInt(context.User, "orgId") ?? RequestLogSource.OrganizationFromPath(path),
            UserId = ClaimInt(context.User, ClaimTypes.NameIdentifier) ?? ClaimInt(context.User, "sub"),
            CallId = source == RequestLogSource.VoiceAgent ? RequestLogSource.CallId(rawRequestBody) : null,
            Method = request.Method,
            Path = Cut(path, 500)!,
            QueryString = request.QueryString.HasValue ? Cut(LogRedactor.RedactPairs(request.QueryString.Value!), 2000) : null,
            StatusCode = status,
            DurationMs = (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
            RequestHeaders = requestHeaders,
            RequestBody = rawRequestBody is null ? null : Describe(rawRequestBody, request.ContentType, requestBytes, requestCut),
            RequestBytes = requestBytes,
            ResponseBody = DescribeResponse(capture, response.ContentType),
            ResponseBytes = capture.TotalBytes,
            ClientIp = context.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Cut(request.Headers.UserAgent.ToString(), 400),
            TraceId = Cut(context.TraceIdentifier, 64)!,
            Error = failure is null ? null : Cut($"{failure.GetType().Name}: {failure.Message}", 1000),
        };
    }

    /// <summary>
    /// The start of the request body, and its full size when known. The body is buffered so the
    /// endpoint can still read all of it afterwards; only the first MaxBodyBytes are read here.
    /// </summary>
    private async Task<(string? Text, long? Bytes, bool Cut)> ReadRequestBodyAsync(HttpRequest request)
    {
        if (request.ContentLength == 0) return (null, 0, false);
        if (request.ContentLength is null && !request.Headers.ContainsKey("Transfer-Encoding")) return (null, null, false);

        if (!IsText(request.ContentType))
            return ($"[{request.ContentType ?? "unknown type"} body not stored]", request.ContentLength, false);

        request.EnableBuffering();
        var buffer = new byte[Math.Max(0, _options.MaxBodyBytes)];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await request.Body.ReadAsync(buffer.AsMemory(read));
            if (n == 0) break;
            read += n;
        }
        // A chunked body has no declared length: when it fills the buffer, the rest is unknown.
        var cut = request.ContentLength is { } length ? length > read : read == buffer.Length && await HasMoreAsync(request.Body);
        request.Body.Position = 0;

        return (Encoding.UTF8.GetString(buffer, 0, read), request.ContentLength ?? (cut ? null : read), cut);
    }

    private string? DescribeResponse(CaptureStream capture, string? contentType)
    {
        if (capture.TotalBytes == 0) return null;
        if (!IsText(contentType)) return $"[{contentType ?? "unknown type"} body not stored]";
        return Describe(Encoding.UTF8.GetString(capture.CapturedBytes), contentType, capture.TotalBytes,
            capture.TotalBytes > _options.MaxBodyBytes);
    }

    private string Describe(string text, string? contentType, long? totalBytes, bool cut)
    {
        var masked = LogRedactor.RedactBody(text, contentType);
        if (!cut) return masked;
        var total = totalBytes is { } t ? $"{t:N0} bytes in total" : "total size unknown";
        return $"{masked}\n…[cut: {total}, first {_options.MaxBodyBytes:N0} bytes kept]";
    }

    private static async Task<bool> HasMoreAsync(Stream body)
    {
        var probe = new byte[1];
        return await body.ReadAsync(probe) > 0;
    }

    private bool IsExcluded(string path) =>
        _options.ExcludedPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static bool IsText(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return true;
        var t = contentType.ToLowerInvariant();
        return t.Contains("json") || t.StartsWith("text/") || t.Contains("xml") || t.Contains("x-www-form-urlencoded");
    }

    private static int? ClaimInt(ClaimsPrincipal user, string type) =>
        int.TryParse(user.FindFirstValue(type), out var id) ? id : null;

    private static string? Cut(string? value, int max) =>
        string.IsNullOrEmpty(value) ? value : value.Length <= max ? value : value[..max];
}
