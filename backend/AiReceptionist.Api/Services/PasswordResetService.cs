using System.Security.Cryptography;
using System.Threading.Channels;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace AiReceptionist.Api.Services;

/// <summary>
/// Forgotten passwords: a 10-digit temporary password by email, which signs in exactly once and
/// only as far as choosing a new password.
///
/// Every step is written to PasswordResets (the full log, never pruned) and to AuditLogs (the
/// account's activity trail). The temporary password is stored only as a BCrypt hash, and the
/// user's own password keeps working until the reset completes, so a reset someone else asked
/// for cannot lock them out.
/// </summary>
public interface IPasswordResetService
{
    /// <summary>Starts a reset for whoever owns <paramref name="email"/>, if anyone does. Says
    /// nothing either way, so the endpoint cannot be used to find out which emails have accounts.</summary>
    Task RequestAsync(string email, string? ip, string? userAgent);

    /// <summary>When <paramref name="password"/> is the user's live temporary password, returns its
    /// reset (not yet spent). A wrong 10-digit guess counts against the reset.</summary>
    Task<PasswordReset?> MatchTemporaryPasswordAsync(User user, string password, string? ip);

    /// <summary>Spends the temporary password and returns the token that lets the user choose a new
    /// one, or null if it was spent a moment ago by another request.</summary>
    Task<(string Token, DateTime ExpiresAt)?> BeginChangeAsync(PasswordReset reset, User user, string? ip);

    Task<CompleteResetResult> CompleteAsync(string changeToken, string newPassword, string? ip);

    /// <summary>The user signed in with their real password, so any reset in flight is withdrawn.</summary>
    Task CancelOpenAsync(User user);
}

public record CompleteResetResult(User? User, string? Error)
{
    public bool Succeeded => User is not null;
}

public class PasswordResetService : IPasswordResetService
{
    /// <summary>How long the emailed password works.</summary>
    public const int TemporaryPasswordMinutes = 60;
    /// <summary>How long the user has to choose a new password once the temporary one is accepted.</summary>
    public const int ChangeWindowMinutes = 15;
    /// <summary>Reset emails one account can be sent in an hour.</summary>
    public const int MaxRequestsPerHour = 3;
    /// <summary>Wrong 10-digit guesses before the temporary password stops working.</summary>
    public const int MaxFailedAttempts = 5;
    public const int MinPasswordLength = 8;
    public const int MaxPasswordLength = 100;

    private readonly IAuthRepository _auth;
    private readonly IPasswordResetRepository _resets;
    private readonly IAuditRepository _audit;
    private readonly PasswordResetMailQueue _mail;
    private readonly ILogger<PasswordResetService> _logger;

    public PasswordResetService(IAuthRepository auth, IPasswordResetRepository resets, IAuditRepository audit,
        PasswordResetMailQueue mail, ILogger<PasswordResetService> logger)
    {
        _auth = auth;
        _resets = resets;
        _audit = audit;
        _mail = mail;
        _logger = logger;
    }

    public async Task RequestAsync(string email, string? ip, string? userAgent)
    {
        var user = await _auth.FindByEmailAsync(email.Trim().ToLowerInvariant());
        if (user is null)
        {
            // No organization to file it under, so the server log is the record.
            _logger.LogInformation("Password reset requested for an email with no account, from {Ip}.", ip);
            return;
        }

        var now = DateTime.UtcNow;
        if (await _resets.CountRequestedSinceAsync(user.Id, now.AddHours(-1)) >= MaxRequestsPerHour)
        {
            await _audit.LogAsync(user.OrganizationId, user.Id, "PasswordResetThrottled",
                $"More than {MaxRequestsPerHour} requests in an hour; no email sent", ip);
            return;
        }

        var temporary = NewTemporaryPassword();
        var resetId = await _resets.CreateAsync(new PasswordReset
        {
            UserId = user.Id,
            OrganizationId = user.OrganizationId,
            TempPasswordHash = BCrypt.Net.BCrypt.HashPassword(temporary),
            Status = PasswordResetStatus.Pending,
            RequestedAt = now,
            RequestedIp = ip,
            RequestedUserAgent = userAgent is { Length: > 400 } ? userAgent[..400] : userAgent,
            ExpiresAt = now.AddMinutes(TemporaryPasswordMinutes),
        });
        await _audit.LogAsync(user.OrganizationId, user.Id, "PasswordResetRequested", $"ResetId={resetId}", ip);

        // Sent in the background: answering before the mail server does keeps the response time
        // the same whether or not the email has an account.
        _mail.Enqueue(new PasswordResetMail(resetId, user.Id, user.OrganizationId, user.FullName, user.Email,
            temporary, now, ip));
    }

    public async Task<PasswordReset?> MatchTemporaryPasswordAsync(User user, string password, string? ip)
    {
        var candidate = Normalize(password);
        if (candidate is null) return null;

        var reset = await _resets.FindPendingAsync(user.Id);
        if (reset is null) return null;

        if (BCrypt.Net.BCrypt.Verify(candidate, reset.TempPasswordHash)) return reset;

        if (await _resets.RecordFailedAttemptAsync(reset.Id, MaxFailedAttempts))
            await _audit.LogAsync(user.OrganizationId, user.Id, "PasswordResetLocked",
                $"ResetId={reset.Id}; {MaxFailedAttempts} wrong temporary passwords", ip);
        return null;
    }

    public async Task<(string Token, DateTime ExpiresAt)?> BeginChangeAsync(PasswordReset reset, User user, string? ip)
    {
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expires = DateTime.UtcNow.AddMinutes(ChangeWindowMinutes);
        if (!await _resets.ConsumeAsync(reset.Id, token, expires, ip)) return null;

        await _audit.LogAsync(user.OrganizationId, user.Id, "PasswordResetTemporaryLogin",
            $"ResetId={reset.Id}; temporary password spent, new password required", ip);
        return (token, expires);
    }

    public async Task<CompleteResetResult> CompleteAsync(string changeToken, string newPassword, string? ip)
    {
        const string expired = "This reset has expired. Request a new temporary password and try again.";

        if (string.IsNullOrWhiteSpace(changeToken)) return new(null, expired);
        var reset = await _resets.FindByChangeTokenAsync(changeToken.Trim());
        if (reset is null) return new(null, expired);

        newPassword ??= "";
        if (newPassword.Length < MinPasswordLength)
            return new(null, $"Use at least {MinPasswordLength} characters.");
        if (newPassword.Length > MaxPasswordLength)
            return new(null, $"Use no more than {MaxPasswordLength} characters.");
        if (string.IsNullOrWhiteSpace(newPassword))
            return new(null, "Your new password can't be only spaces.");
        // The emailed password has been used once and must never work again — including by being
        // chosen as the new one.
        if (BCrypt.Net.BCrypt.Verify(Normalize(newPassword) ?? newPassword, reset.TempPasswordHash))
            return new(null, "Choose a password of your own, not the temporary one.");

        var user = await _auth.FindByIdAsync(reset.UserId);
        if (user is null) return new(null, expired);

        if (!await _resets.CompleteAsync(reset.Id, user.Id, BCrypt.Net.BCrypt.HashPassword(newPassword), ip))
            return new(null, expired);

        // Whoever might have been signed in as them before the reset is signed out now.
        await _auth.RevokeAllForUserAsync(user.Id);
        await _audit.LogAsync(user.OrganizationId, user.Id, "PasswordResetCompleted",
            $"ResetId={reset.Id}; password changed, other sessions signed out", ip);
        return new(user, null);
    }

    public Task CancelOpenAsync(User user) =>
        _resets.CancelOpenAsync(user.Id, "Signed in with their own password");

    /// <summary>Ten digits from the cryptographic generator: 10^10 possibilities, against at most
    /// <see cref="MaxFailedAttempts"/> guesses within <see cref="TemporaryPasswordMinutes"/>.</summary>
    internal static string NewTemporaryPassword() =>
        string.Create(10, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        });

    /// <summary>The ten digits in what was typed, forgiving the spaces or dashes a person might
    /// add while copying them. Null when it cannot be a temporary password at all.</summary>
    internal static string? Normalize(string? typed)
    {
        if (string.IsNullOrEmpty(typed)) return null;
        var digits = new string(typed.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        return digits.Length == 10 && digits.All(char.IsAsciiDigit) ? digits : null;
    }
}

/// <summary>What the mail worker needs to send one reset email. Holds the temporary password in
/// memory only until it is sent.</summary>
public record PasswordResetMail(
    int ResetId, int UserId, int OrganizationId, string FullName, string Email,
    string TemporaryPassword, DateTime RequestedAtUtc, string? RequestedIp);

/// <summary>Hands reset emails from the request to <see cref="PasswordResetMailWorker"/>.</summary>
public class PasswordResetMailQueue
{
    private readonly Channel<PasswordResetMail> _channel =
        Channel.CreateBounded<PasswordResetMail>(new BoundedChannelOptions(500)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });

    public void Enqueue(PasswordResetMail mail) => _channel.Writer.TryWrite(mail);

    public IAsyncEnumerable<PasswordResetMail> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>Sends queued reset emails and records in the reset log whether each one went.</summary>
public class PasswordResetMailWorker : BackgroundService
{
    private readonly PasswordResetMailQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly IEmailSender _email;
    private readonly IConfiguration _config;
    private readonly IHostEnvironment _env;
    private readonly ILogger<PasswordResetMailWorker> _logger;

    public PasswordResetMailWorker(PasswordResetMailQueue queue, IServiceScopeFactory scopes, IEmailSender email,
        IConfiguration config, IHostEnvironment env, ILogger<PasswordResetMailWorker> logger)
    {
        _queue = queue;
        _scopes = scopes;
        _email = email;
        _config = config;
        _env = env;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var mail in _queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await SendAsync(mail, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not record the outcome of password reset {ResetId}.", mail.ResetId);
            }
        }
    }

    private async Task SendAsync(PasswordResetMail mail, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var resets = scope.ServiceProvider.GetRequiredService<IPasswordResetRepository>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditRepository>();

        if (!_email.Configured)
        {
            if (_env.IsDevelopment())
            {
                // Lets the flow be tried on a developer machine with no mail server. Never in
                // production, where the log is not somewhere a password should appear.
                _logger.LogWarning(
                    "SMTP is not configured, so the reset email was not sent. Development only — temporary password for {Email}: {Password}",
                    mail.Email, mail.TemporaryPassword);
                await resets.MarkEmailSentAsync(mail.ResetId);
                return;
            }

            _logger.LogError("Password reset {ResetId} could not be emailed: SMTP is not configured (Smtp:Host, Smtp:FromAddress).",
                mail.ResetId);
            await resets.MarkEmailFailedAsync(mail.ResetId, "SMTP is not configured");
            await audit.LogAsync(mail.OrganizationId, mail.UserId, "PasswordResetEmailFailed",
                $"ResetId={mail.ResetId}; SMTP is not configured");
            return;
        }

        var content = PasswordResetEmail.Build(new PasswordResetEmail.Details(
            BrandName: AppUrls.BrandName(_config),
            FullName: mail.FullName,
            Email: mail.Email,
            TemporaryPassword: mail.TemporaryPassword,
            ValidMinutes: PasswordResetService.TemporaryPasswordMinutes,
            SignInUrl: $"{AppUrls.BaseUrl(_config)}/login",
            RequestedAtUtc: mail.RequestedAtUtc,
            RequestedFromIp: mail.RequestedIp));

        try
        {
            await _email.SendAsync(new EmailMessage(mail.Email, mail.FullName, content.Subject, content.Html, content.Text),
                cancellationToken);
            await resets.MarkEmailSentAsync(mail.ResetId);
            await audit.LogAsync(mail.OrganizationId, mail.UserId, "PasswordResetEmailSent", $"ResetId={mail.ResetId}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Password reset {ResetId} could not be emailed.", mail.ResetId);
            await resets.MarkEmailFailedAsync(mail.ResetId, ex.Message);
            await audit.LogAsync(mail.OrganizationId, mail.UserId, "PasswordResetEmailFailed",
                $"ResetId={mail.ResetId}; {ex.GetType().Name}: {ex.Message}");
        }
    }
}
