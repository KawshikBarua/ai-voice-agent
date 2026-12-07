using System.Text;
using System.Threading.RateLimiting;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Data.Repositories.Interface;
using AiReceptionist.Api.Middleware;
using AiReceptionist.Api.Services;
using AiReceptionist.Api.Services.Interface;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;

// One-off setup: `dotnet run --project backend/AiReceptionist.Api -- vapid` prints a fresh key
// pair for browser notifications and exits. Kept as a command rather than generated on the fly,
// because the pair has to outlive restarts: a browser only accepts pushes signed by the key it
// subscribed against, so regenerating silently would unsubscribe every device at once.
if (args.Length > 0 && args[0].Equals("vapid", StringComparison.OrdinalIgnoreCase))
{
    var (vapidPublic, vapidPrivate) = VapidKeys.Generate();
    Console.WriteLine("Add these to appsettings.Local.json (which is git-ignored):");
    Console.WriteLine();
    Console.WriteLine("  \"Push\": {");
    Console.WriteLine($"    \"PublicKey\": \"{vapidPublic}\",");
    Console.WriteLine($"    \"PrivateKey\": \"{vapidPrivate}\",");
    Console.WriteLine("    \"Subject\": \"mailto:you@yourbusiness.com\"");
    Console.WriteLine("  }");
    Console.WriteLine();
    Console.WriteLine("The public key is handed to every browser that subscribes. Keep the private");
    Console.WriteLine("key secret, and do not replace the pair once devices are registered.");
    return;
}

// `-- secret-key` prints a new Secrets:EncryptionKey and exits (see SecretProtector).
if (args.Length > 0 && args[0].Equals("secret-key", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Add to appsettings.Local.json (git-ignored) or the host's settings, and back it up:");
    Console.WriteLine($"  \"Secrets\": {{ \"EncryptionKey\": \"{SecretProtector.NewKey()}\" }}");
    return;
}

// `dotnet run --project backend/AiReceptionist.Api -- seed-tenants` creates the client business
// accounts and exits instead of serving. Unlike `vapid` above it cannot be handled here: it needs
// the database schema and the geocoder, both of which come out of the host built below. So it is
// only noted here — and stripped from the arguments, because the configuration binder rejects a
// bare word it cannot read as a setting.
var seedTenants = args.Length > 0 && args[0].Equals("seed-tenants", StringComparison.OrdinalIgnoreCase);

// `-- seed-scenario <name>` puts a test tenant into a fixed billing state (see ScenarioSeeder).
// Same reasoning as seed-tenants: it needs the initialized schema, and both words are stripped.
var seedScenario = args.Length > 0 && args[0].Equals("seed-scenario", StringComparison.OrdinalIgnoreCase);
var scenarioName = seedScenario && args.Length > 1 ? args[1] : null;

var builder = WebApplication.CreateBuilder(
    seedTenants ? args[1..] : seedScenario ? args[Math.Min(2, args.Length)..] : args);

// Git-ignored local secrets (e.g. LiveKit keys) — see appsettings.Local.json
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// Request bodies here are small JSON documents; the framework default of about 30 MB is far more
// than any of them needs. Set for Kestrel and for in-process IIS hosting.
var maxBodyBytes = builder.Configuration.GetValue("Limits:MaxRequestBodyBytes", 1_048_576L);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxBodyBytes);
builder.Services.Configure<IISServerOptions>(o => o.MaxRequestBodySize = maxBodyBytes);

// A malformed Secrets:EncryptionKey stops the start here rather than failing on first use.
SecretProtector.ReadKey(builder.Configuration);

// ---------- Services ----------
builder.Services.AddControllers();
builder.Services.AddSingleton<ILoginThrottle, LoginThrottle>();

// Swagger is served in Development only (see the pipeline below), so only build the generator
// there — production then has nothing registered that a stray UseSwagger() could expose.
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();
}

builder.Services.AddHttpContextAccessor();
builder.Services.AddResponseCompression();

// Payload encryption for the web app (see PayloadEncryptionMiddleware). Singleton: it owns the
// RSA key pair the browser wraps its per-session AES key with, plus the live sessions.
builder.Services.AddSingleton<IPayloadKeyRing, PayloadKeyRing>();

// ---------- Cache ----------
// Redis when there is one, an in-process dictionary when there is not. Both sit behind
// IDistributedCache, so nothing downstream knows or cares which is running — a developer needs no
// extra service, and a deployment with several instances gets one cache they all share (a
// per-instance cache would have each of them holding its own idea of a tenant's settings).
var redis = builder.Configuration.GetConnectionString("Redis");
if (string.IsNullOrWhiteSpace(redis))
{
    builder.Services.AddDistributedMemoryCache();
}
else
{
    builder.Services.AddStackExchangeRedisCache(options =>
    {
        options.Configuration = redis;
        // Keyed per application rather than per instance: two instances of this API must share
        // entries, and anything else on the same Redis must not collide with them.
        options.InstanceName = "aireceptionist:";
    });
}
builder.Services.AddSingleton<ICache, Cache>();
// In-process only, for credentials that must never reach the shared cache (see CacheTtl.Secret).
builder.Services.AddMemoryCache();

builder.Services.AddSingleton<IDbConnectionFactory, DbConnectionFactory>();
builder.Services.AddScoped<ITenantProvider, TenantProvider>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<IPromptBuilderService, PromptBuilderService>();
builder.Services.AddScoped<IKnowledgeLookupService, KnowledgeLookupService>();

// LiveKit (SRS §14–15): connecting agents and routing numbers. The agent reports each call as it
// ends, and LiveKit's webhook is the net under that; both record through the same service.
builder.Services.AddHttpClient<ILiveKitService, LiveKitService>();
builder.Services.AddScoped<ICallRecorder, CallRecorder>();
// Ends calls still marked in progress once the agent has stopped reporting them.
builder.Services.AddHostedService<QuietCallWorker>();

// Transferred-call intent capture: mine transcripts for booking intent (Anthropic)
builder.Services.AddHttpClient<ICallIntentService, CallIntentService>();
builder.Services.AddHostedService<CallIntentWorker>();

// Request log: every API call with its request and response, secrets masked (see
// RequestLoggingMiddleware). Entries are queued in memory and written in batches by a background
// writer, so logging never slows a request and a database hiccup costs log rows, not requests.
builder.Services.Configure<RequestLoggingOptions>(builder.Configuration.GetSection(RequestLoggingOptions.Section));
builder.Services.AddSingleton<IRequestLogQueue, RequestLogQueue>();
builder.Services.AddSingleton<IRequestLogRepository, RequestLogRepository>();
builder.Services.AddHostedService<RequestLogWriter>();
builder.Services.AddHostedService<RefreshTokenPurgeWorker>();

// Coverage areas: is the address a caller just gave one this business will travel to?
// Geocoding is a singleton because the rate limiter and cache it holds have to be shared by the
// whole process — Nominatim's usage policy is one request per second per application, not per
// tenant. The named client carries the User-Agent that policy also requires.
builder.Services.AddHttpClient(GeocodingService.HttpClientName,
    (sp, http) => GeocodingService.ConfigureClient(http, sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<IGeocodingService, GeocodingService>();
builder.Services.AddScoped<IServiceAreaService, ServiceAreaService>();

builder.Services.AddScoped<IAuthRepository, AuthRepository>();
builder.Services.AddScoped<ICustomerRepository, CustomerRepository>();
builder.Services.AddScoped<IAppointmentRepository, AppointmentRepository>();
builder.Services.AddScoped<IEmployeeRepository, EmployeeRepository>();
builder.Services.AddScoped<INotificationRepository, NotificationRepository>();
builder.Services.AddScoped<ICatalogRepository, CatalogRepository>();
builder.Services.AddScoped<ICallRepository, CallRepository>();
builder.Services.AddScoped<IKnowledgeRepository, KnowledgeRepository>();
builder.Services.AddScoped<IHolidayRepository, HolidayRepository>();
builder.Services.AddScoped<ISettingsRepository, SettingsRepository>();
builder.Services.AddScoped<IDashboardRepository, DashboardRepository>();
builder.Services.AddScoped<IAuditRepository, AuditRepository>();
builder.Services.AddScoped<IAiToolsRepository, AiToolsRepository>();
builder.Services.AddScoped<ICallActionSuggestionRepository, CallActionSuggestionRepository>();
builder.Services.AddScoped<ILiveKitConnectionRepository, LiveKitConnectionRepository>();
builder.Services.AddScoped<IPromptTemplateRepository, PromptTemplateRepository>();
builder.Services.AddScoped<IBusinessLocationRepository, BusinessLocationRepository>();

// Forgotten passwords: a temporary password by email, logged in PasswordResets. Emails go out from a
// background worker so the request answers in the same time whether or not the address has an account.
builder.Services.AddSingleton(builder.Configuration.GetSection("Smtp").Get<SmtpOptions>() ?? new SmtpOptions());
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddScoped<IPasswordResetRepository, PasswordResetRepository>();
builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
builder.Services.AddSingleton<PasswordResetMailQueue>();
builder.Services.AddHostedService<PasswordResetMailWorker>();


// Billing: tiers, Stripe, usage periods and the overage carried to the next invoice.
// ---------- Browser notifications (Web Push) ----------
// The owner is not sitting in the dashboard, so a booking taken overnight — or an emergency taken
// at any hour — is invisible until they next sign in. Web Push reaches the phone with the app
// closed and costs nothing to send: the VAPID pair below is generated by this deployment for
// itself, and delivery rides on the browser vendors' own push services.
var pushOptions = builder.Configuration.GetSection("Push").Get<PushOptions>() ?? new PushOptions();
builder.Services.AddSingleton(pushOptions);
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddHostedService<AlertEscalationWorker>();

// A typed client so the handler is pooled and rotated like every other outbound call. The VAPID
// credential is attached here rather than per-send: it identifies the deployment, not the message.
// The endpoint URL comes from a browser, so the connection itself refuses non-public addresses.
builder.Services.AddHttpClient(nameof(PushServiceClient))
    .ConfigurePrimaryHttpMessageHandler(PublicNetworkGuard.CreateHandler)
    .AddTypedClient((http, sp) =>
    {
        var options = sp.GetRequiredService<PushOptions>();
        var client = new PushServiceClient(http);
        if (options.Configured)
            client.DefaultAuthentication = new VapidAuthentication(options.PublicKey!, options.PrivateKey!)
            {
                Subject = options.Subject,
            };
        return client;
    });

builder.Services.AddScoped<IBillingRepository, BillingRepository>();
builder.Services.AddSingleton<IStripeGateway, StripeGateway>();
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddHostedService<BillingPeriodWorker>();
// The webhook is the fast path for payments; this is the guarantee. It re-reads what Stripe has
// actually collected and applies anything no delivery ever arrived for.
builder.Services.AddHostedService<BillingReconciliationWorker>();

// Whether an organization may be answered at all. Read by the agent as each call starts and by every
// live-call tool, so a customer on no plan — or one who has stopped paying — is not served.
builder.Services.AddScoped<ICallEntitlementService, CallEntitlementService>();

// JWT authentication (SRS §5, §20)
var jwtSecret = Environment.GetEnvironmentVariable("JWT__SECRET") ?? builder.Configuration["Jwt:Secret"];

// The signing key is the single thing standing between an attacker and a forged token for any
// tenant or role (orgId + role are claims). A shipped placeholder is public knowledge, so refuse
// to start on one rather than run a silently-forgeable system.
if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32 ||
    jwtSecret.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        "Jwt:Secret is missing, too short, or still the placeholder. Set a random secret of at " +
        "least 32 characters via the JWT__SECRET environment variable (or Jwt:Secret in " +
        "appsettings.Local.json) before starting the API.");
}
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ClockSkew = TimeSpan.FromSeconds(30)
        };
        // A valid signature and expiry are not enough: the token's session, user, role and
        // organization are read back on every request, so signing out or a revocation takes effect
        // at once (see SessionCheck). A database error is not caught here — it surfaces as a 500,
        // so an outage never reads as "signed out" and throws everyone out of the app.
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var auth = context.HttpContext.RequestServices.GetRequiredService<IAuthRepository>();
                var refusal = await SessionCheck.RefusalAsync(context.Principal!, auth);
                if (refusal is not null) context.Fail(refusal);
            },
        };
    });
builder.Services.AddAuthorization();

// CORS restricted to the frontend origin (SRS §20)
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
// AllowCredentials is required for the httpOnly refresh cookie to be sent on cross-origin
// calls. It is only legal alongside an explicit origin list (never AllowAnyOrigin).
builder.Services.AddCors(options =>
    options.AddPolicy("Frontend", policy =>
        policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

// Rate limiting (SRS §20 — Redis-backed in production; in-memory fixed window here)
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = (context, _) =>
    {
        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("RateLimit")
            .LogWarning("Rate limit hit on {Path} from {Ip}.", context.HttpContext.Request.Path,
                context.HttpContext.Connection.RemoteIpAddress);
        return ValueTask.CompletedTask;
    };
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        // The agent's live-call tools, its call configs and reports (one every half minute for every
        // call in progress), and LiveKit's webhooks arrive from few IPs at high volume — give them their
        // own generous bucket so calls are never throttled mid-conversation, nor refused at the start.
        var path = ctx.Request.Path.Value ?? "";
        if (path.StartsWith("/api/v1/ai/tools", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/v1/voice/agent", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/v1/webhooks", StringComparison.OrdinalIgnoreCase))
            // Per client IP: one shared bucket would let any anonymous caller use it up and cut
            // off live calls and the Stripe and LiveKit webhooks for everybody.
            return RateLimitPartition.GetFixedWindowLimiter(
                $"voice:{ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 3000, Window = TimeSpan.FromMinutes(1) });

        return RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 200, Window = TimeSpan.FromMinutes(1) });
    });
    // Credential endpoints (login / register / refresh) get a tight bucket to stop online
    // password guessing. It MUST be partitioned per client IP: a single shared limiter would
    // let one attacker burn the whole allowance and lock every tenant out of signing in.
    options.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(
        $"login:{ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));

    // Token refresh is a legitimate per-page-load operation (the access token is held in
    // memory only), so it needs far more headroom than password entry — but still capped.
    options.AddPolicy("refresh", ctx => RateLimitPartition.GetFixedWindowLimiter(
        $"refresh:{ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddHealthChecks();

var app = builder.Build();

// ---------- Database bootstrap (creates AiDB + schema + demo seed) ----------
try
{
    DbInitializer.Initialize(app.Configuration, app.Logger, app.Environment.IsDevelopment());
}
catch (Exception ex)
{
    app.Logger.LogError(ex,
        "Could not initialize AiDB. Ensure PostgreSQL is running and the connection string is correct. " +
        "The API will start, but database calls will fail until the database is available.");
}

// The seed-tenants command (see the top of this file). Runs against the schema just initialized,
// prints the accounts' sign-in details and exits without serving.
if (seedTenants)
{
    await TenantSeeder.RunAsync(app.Services, app.Configuration, app.Logger);
    return;
}

if (seedScenario)
{
    Environment.ExitCode = await ScenarioSeeder.RunAsync(scenarioName, app.Configuration, app.Logger);
    return;
}

// ---------- Secret hygiene ----------
// The LiveKit secret is not merely an API credential: it signs inbound webhooks and call tokens, so
// leaking it lets an attacker forge traffic into this API rather than just spend LiveKit credits.
// Because GetEffectiveAsync accepts LiveKit:ApiSecret from any configuration source, a secret pasted
// into a tracked file works silently while shipping with the repo — the failure mode is invisible at
// runtime, so report it at boot instead.
foreach (var (key, label) in new[]
{
    ("Jwt:Secret", "JWT signing key"),
    ("Platform:AdminKey", "platform administration key"),
    ("Anthropic:ApiKey", "Anthropic API key"),
    ("Smtp:Password", "SMTP password"),
    ("Push:PrivateKey", "web push (VAPID) private key"),
    ("Stripe:SecretKey", "Stripe secret key"),
    ("Stripe:WebhookSecret", "Stripe webhook signing secret"),
    ("LiveKit:ApiSecret", "LiveKit API secret"),
    ("VoiceAgent:Secret", "voice agent shared secret"),
})
{
    foreach (var file in TrackedConfigFilesFor(app.Configuration, key))
        app.Logger.LogWarning(
            "SECURITY: {Label} ({Key}) is present in {File}, which is not git-ignored. Move it to " +
            "appsettings.Local.json or an environment variable, then rotate the exposed value.",
            label, key, file);
}

// Silence here would be the worst outcome: notifications that were never going to arrive look
// exactly like notifications nobody happened to send.
if (!string.IsNullOrWhiteSpace(pushOptions.PublicKey) && !VapidKeys.IsValidPublicKey(pushOptions.PublicKey))
{
    app.Logger.LogWarning(
        "Push:PublicKey is not a valid VAPID public key (it must be a 65-byte uncompressed P-256 " +
        "point, base64url). Browsers will refuse to subscribe. Generate a pair with: dotnet run " +
        "--project backend/AiReceptionist.Api -- vapid");
}
// Apple is the strict one here, and it fails in the least obvious way: Android and desktop keep
// working, so the deployment looks healthy while every iPhone silently receives nothing.
else if (pushOptions.Configured && !pushOptions.SubjectUsable)
{
    app.Logger.LogWarning(
        "Push:Subject is {Subject}, which Apple's push service will reject — iPhones and iPads " +
        "will register successfully and then never receive a notification, while Android and " +
        "desktop keep working. Set it to a routable address you own, e.g. mailto:you@yourdomain.com " +
        "or https://yourdomain.com, in appsettings.Local.json or PUSH__SUBJECT.",
        pushOptions.Subject);
}
else if (!pushOptions.Configured)
{
    app.Logger.LogInformation(
        "Browser notifications are off — no VAPID key pair in Push:PublicKey / Push:PrivateKey. " +
        "Alerts still queue on the dashboard. Generate a pair with: dotnet run --project " +
        "backend/AiReceptionist.Api -- vapid");
}

// The "_"-prefixed entries in appsettings.json are documentation — nothing reads them — so a real
// secret parked there is exposed for no functional benefit. Prose has spaces; secrets do not.
foreach (var slot in new[] { "Jwt:_Secret", "Platform:_AdminKey" })
{
    if (app.Configuration[slot] is { Length: > 0 } note && !note.Contains(' '))
        app.Logger.LogWarning(
            "SECURITY: {Slot} in appsettings.json holds a value that looks like a real secret. That " +
            "entry is a comment and is never read — delete it and rotate the value.", slot);
}

// A key resolved from configuration rather than the LiveKitConnection row still works, but it means
// the super admin console is not the source of truth and rotation needs a redeploy.
try
{
    using var scope = app.Services.CreateScope();
    var stored = await scope.ServiceProvider.GetRequiredService<ILiveKitConnectionRepository>().GetAsync();
    if (string.IsNullOrWhiteSpace(stored?.ApiSecret) && !string.IsNullOrWhiteSpace(app.Configuration["LiveKit:ApiSecret"]))
        app.Logger.LogWarning(
            "The LiveKit keys are resolving from configuration, not the LiveKitConnection row. Set them in " +
            "the super admin console (LiveKit) so they can be rotated without a redeploy.");
}
catch (Exception ex)
{
    app.Logger.LogDebug(ex, "Skipped the LiveKit key source check (database unavailable).");
}

// ---------- Pipeline ----------
// First, so everything after it sees the real client address and scheme.
if (ProxySetup.FromConfiguration(app.Configuration) is { } forwarded)
    app.UseForwardedHeaders(forwarded);
app.UseMiddleware<ExceptionMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();

// Swagger publishes a complete map of every endpoint and payload shape — useful to an attacker
// probing production, so keep it to non-production environments.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    app.UseHsts();
}
// Off by default: many hosts redirect to HTTPS themselves, and some terminate TLS in front of the app.
if (app.Configuration.GetValue("Https:Redirect", false))
    app.UseHttpsRedirection();

app.UseResponseCompression();

// A single-site deploy (deploy/monsterasp) ships the built frontend in wwwroot, so the SPA and
// /api share one origin and the client's relative /api/v1 base needs no proxy. Locally there is no
// wwwroot and the Vite dev server keeps serving the UI. Static files answer before CORS and payload
// encryption so neither ever sees an asset request.
var servesSpa = app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists;
if (servesSpa)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.UseCors("Frontend");

// Before payload decryption, so a flood is turned away without spending work on its bodies.
app.UseRateLimiter();

// Payload encryption sits inside compression (so what goes on the wire is the compressed form
// of the sealed body, and Content-Encoding still describes it) and inside CORS (so the browser
// is allowed to read a session-expired response and retry the handshake). Everything after this
// point — rate limiter rejections, 401s, validation errors, controller output — is sealed for a
// client that presents a session; LiveKit, the voice agent and the platform endpoints are exempt by path.
if (app.Configuration.GetValue("Encryption:Enabled", true))
    app.UseMiddleware<PayloadEncryptionMiddleware>();

// Inside payload encryption, so the log holds the decrypted request and the response before it is
// sealed; outside authentication, so refused (401) requests are logged too.
app.UseMiddleware<RequestLoggingMiddleware>();

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health");

if (servesSpa)
{
    // Client-side routes (/calls, /settings/...) load the SPA shell. An unknown /api path stays a
    // 404: handing the client an HTML page where it expects JSON turns a typo into a parse error.
    app.MapFallback("/api/{**rest}", context =>
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    });
    app.MapFallbackToFile("index.html");
}

app.Run();

/// <summary>Tracked (non "*.Local.json") config files carrying a value for <paramref name="key"/>.
/// Every provider is inspected rather than just the winning one, because a committed secret that
/// happens to be shadowed by a local override is still a committed secret.</summary>
static IEnumerable<string> TrackedConfigFilesFor(IConfiguration config, string key)
{
    if (config is not IConfigurationRoot root) yield break;

    foreach (var provider in root.Providers)
    {
        if (!provider.TryGet(key, out var value) || string.IsNullOrWhiteSpace(value)) continue;

        if ((provider as FileConfigurationProvider)?.Source.Path is { } path &&
            !path.Contains(".Local.", StringComparison.OrdinalIgnoreCase))
            yield return path;
    }
}
