using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace AiReceptionist.Api.Common;

/// <summary>
/// Behind a reverse proxy every request appears to come from the proxy, so all visitors would share
/// one rate limit. List the proxy's addresses in <c>ForwardedHeaders:KnownProxies</c> to take the
/// real client address from its headers. Headers from anyone else are ignored, and with nothing
/// listed this is off.
/// </summary>
public static class ProxySetup
{
    public static ForwardedHeadersOptions? FromConfiguration(IConfiguration config)
    {
        var proxies = config.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
        if (proxies.Length == 0) return null;

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
        };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var proxy in proxies)
            options.KnownProxies.Add(IPAddress.Parse(proxy));
        return options;
    }
}
