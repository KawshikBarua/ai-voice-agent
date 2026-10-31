using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AiReceptionist.Api.Common;

/// <summary>
/// Authenticates the LiveKit voice agent (the Node worker in /agent) to this API with a shared secret
/// in <c>X-Agent-Key</c>: when it fetches a tenant's call configuration, and when it calls a tool
/// during a live call.
///
/// Fails closed like <see cref="PlatformKeyAttribute"/>: with no secret configured, the agent is
/// refused rather than let in. The tool endpoints read customer records and book or cancel
/// appointments for whichever organization the URL names, so an open door here is an open door to
/// every tenant.
/// </summary>
public sealed class VoiceAgentKeyAttribute : Attribute, IAsyncActionFilter
{
    public const string HeaderName = "X-Agent-Key";
    public const string ConfigKey = "VoiceAgent:Secret";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        if (!Matches(config, http.Request.Headers[HeaderName].ToString()))
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("VoiceAgentKey").LogWarning(
                "Rejected voice agent request to {Path} from {Ip}: {Header} missing, wrong, or {ConfigKey} not configured.",
                http.Request.Path, http.Connection.RemoteIpAddress, HeaderName, ConfigKey);
            context.Result = new UnauthorizedObjectResult(new { error = "Invalid agent key." });
            return;
        }

        await next();
    }

    /// <summary>Whether <paramref name="presented"/> is the configured secret. False whenever no
    /// usable secret is configured (missing, under 32 characters, or still a placeholder).</summary>
    public static bool Matches(IConfiguration config, string? presented)
    {
        var expected = config[ConfigKey];
        if (string.IsNullOrWhiteSpace(expected) || expected.Length < 32 ||
            expected.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(presented))
            return false;

        var left = Encoding.UTF8.GetBytes(presented);
        var right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}
