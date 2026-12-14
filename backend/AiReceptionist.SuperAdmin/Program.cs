using AiReceptionist.SuperAdmin.Data;
using AiReceptionist.SuperAdmin.Data.Repositories;
using AiReceptionist.SuperAdmin.Data.Repositories.Interface;
using AiReceptionist.SuperAdmin.Security;
using AiReceptionist.SuperAdmin.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;

// `-- totp` prints a new secret for two-step sign-in and exits.
if (args.Length > 0 && args[0].Equals("totp", StringComparison.OrdinalIgnoreCase))
{
    var secret = Totp.NewSecret();
    Console.WriteLine("1. Add it to your authenticator app (enter a setup key, time based):");
    Console.WriteLine($"     {secret}");
    Console.WriteLine("2. Add it to appsettings.Local.json (git-ignored) or the host's settings:");
    Console.WriteLine($"     \"ConsoleMfa\": {{ \"TotpSecret\": \"{secret}\" }}");
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Git-ignored local secrets (Platform:AdminKey, connection string overrides).
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// ---------- Services ----------
builder.Services.AddControllersWithViews();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<ConsoleMfa>();
builder.Services.AddSingleton<ConsoleSessions>();

builder.Services.AddSingleton<IDbConnectionFactory, DbConnectionFactory>();
builder.Services.AddScoped<IPlatformAuthRepository, PlatformAuthRepository>();
builder.Services.AddScoped<IOrganizationRepository, OrganizationRepository>();
builder.Services.AddScoped<IUserAccountRepository, UserAccountRepository>();
builder.Services.AddScoped<IBillingRepository, BillingRepository>();
builder.Services.AddScoped<ILandingContentRepository, LandingContentRepository>();
builder.Services.AddScoped<IRequestLogReader, RequestLogReader>();
builder.Services.AddScoped<IBillingService, BillingService>();

// The public marketing site is a separate React app on its own origin, so its browser needs
// permission to read /api/landing-content. Origins are listed in configuration rather than
// wildcarded: the endpoint is anonymous, and a wildcard would let any page on the internet embed
// this console's responses.
var landingOrigins = builder.Configuration.GetSection("Landing:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5400"];
builder.Services.AddCors(options =>
    options.AddPolicy(AiReceptionist.SuperAdmin.Controllers.LandingController.CorsPolicy, policy =>
    {
        policy.WithMethods("GET").WithHeaders("Accept", "Content-Type");

        if (builder.Environment.IsDevelopment())
        {
            // Any loopback port is fine while developing. A dev server that finds its usual port
            // busy moves to the next one, and pinning the allowlist to a single port turns that
            // into a CORS error that reads as a bug in this app rather than a busy port.
            // Loopback only — this is not a wildcard, and it never applies outside Development.
            policy.SetIsOriginAllowed(origin =>
                Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback);
        }
        else
        {
            policy.WithOrigins(landingOrigins);
        }
    }));

// The platform key authenticates this app to the tenant API's /api/v1/platform endpoints, which
// can rotate the LiveKit credentials and re-point any tenant's agent. A shipped placeholder is
// public knowledge, so refuse to start on one rather than run with a guessable console-to-API link.
var platformKey = Environment.GetEnvironmentVariable("PLATFORM__ADMINKEY")
    ?? builder.Configuration["Platform:AdminKey"];
if (string.IsNullOrWhiteSpace(platformKey) || platformKey.Length < 32 ||
    platformKey.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        "Platform:AdminKey is missing, shorter than 32 characters, or still the placeholder. Set the " +
        "same random value here (appsettings.Local.json or PLATFORM__ADMINKEY) and in AiReceptionist.Api " +
        "before starting the console.");
}

var apiBaseUrl = builder.Configuration["Platform:ApiBaseUrl"] ?? "http://localhost:5200";
builder.Services.AddHttpClient<IPlatformApiClient, PlatformApiClient>(http =>
{
    http.BaseAddress = new Uri(apiBaseUrl.TrimEnd('/') + "/");
    http.DefaultRequestHeaders.Add("X-Platform-Key", platformKey);
    // A sync makes several calls to LiveKit's telephony API, and a timeout here looks like a failed
    // sync, so it is given plenty of room.
    http.Timeout = TimeSpan.FromSeconds(180);
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "SuperAdmin.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        // Development runs on plain http://localhost; anywhere else the cookie is the session,
        // so it must never travel in the clear.
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.LoginPath = "/account/login";
        options.LogoutPath = "/account/logout";
        options.AccessDeniedPath = "/account/login";
        options.ExpireTimeSpan = ConsoleSessions.IdleLimit(builder.Configuration);
        options.SlidingExpiration = true;
        // A genuine cookie is not enough: signing out, a new password or losing the super admin role
        // takes effect on the next request, for every copy of the cookie. A database error is not
        // caught here: it is a 500, not a sign-out.
        options.Events.OnValidatePrincipal = async context =>
        {
            var services = context.HttpContext.RequestServices;
            var sessions = services.GetRequiredService<ConsoleSessions>();
            var id = context.Principal?.FindFirst(ConsoleSessions.Claim)?.Value;
            var hash = sessions.UserOf(id) is { } userId
                ? await services.GetRequiredService<IPlatformAuthRepository>().SuperAdminPasswordHashAsync(userId)
                : null;
            if (sessions.IsLive(id, hash, DateTimeOffset.UtcNow)) return;

            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        };
    });

// Every page requires a signed-in SuperAdmin unless it opts out with [AllowAnonymous].
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireRole("SuperAdmin")
        .Build());

// Password guessing against the operator accounts is throttled per client IP.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(AiReceptionist.SuperAdmin.Controllers.AccountController.LoginPolicy, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

// Reads the secret now, so a malformed one stops the start rather than the first sign-in.
if (!app.Services.GetRequiredService<ConsoleMfa>().Enabled && !app.Environment.IsDevelopment())
    app.Logger.LogWarning("SECURITY: two-step sign-in is off. Run `-- totp` and set {Key}.", ConsoleMfa.ConfigKey);

// ---------- Database bootstrap (platform tables inside the existing AiDB) ----------
try
{
    PlatformDbInitializer.Initialize(app.Configuration, app.Logger);
}
catch (Exception ex)
{
    app.Logger.LogError(ex,
        "Could not initialize the database schema. Ensure PostgreSQL is running, the database exists and " +
        "the connection string is correct. The console will start, but database calls will fail until then.");
}

// ---------- Pipeline ----------
// Behind a reverse proxy, list its addresses so rate limits see the real client.
var proxies = app.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
if (proxies.Length > 0)
{
    var forwarded = new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
                           Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
    };
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Clear();
    foreach (var proxy in proxies)
        forwarded.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
    app.UseForwardedHeaders(forwarded);
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/home/error");
    app.UseHsts();
}

app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers["Referrer-Policy"] = "same-origin";
    // The views use small inline scripts, so script sources are not restricted here.
    headers.ContentSecurityPolicy = "object-src 'none'; base-uri 'self'; frame-ancestors 'none'";
    return next();
});

app.UseStaticFiles();
app.UseRouting();
// Must sit between routing and authorization so the preflight and the actual cross-origin GET
// both carry the policy's headers.
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(name: "default", pattern: "{controller=Dashboard}/{action=Index}/{id?}");

app.Run();
