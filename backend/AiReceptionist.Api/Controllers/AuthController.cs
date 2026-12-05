using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services;
using AiReceptionist.Api.Services.Interface;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AiReceptionist.Api.Controllers;

/// <summary><paramref name="RememberMe"/> is the "Keep me signed in" tick. False issues the refresh
/// cookie as a session cookie, so closing the browser ends the session; true keeps it for
/// <see cref="ITokenService.RefreshTokenDays"/>. Defaults to false for callers that omit it —
/// the safer of the two on a shared machine.</summary>
public record LoginRequest(
    [Required, StringLength(256)] string Email,
    [Required, StringLength(200)] string Password,
    bool RememberMe = false);

/// <summary>Body is optional — the refresh token normally travels in the httpOnly cookie.
/// Retained so existing callers that post the token explicitly keep working.</summary>
public record RefreshRequest(string? RefreshToken);

/// <summary>The refresh token is deliberately absent: it is issued as an httpOnly cookie so
/// page scripts (and therefore any XSS) cannot read it. Only the short-lived access token is
/// handed to JavaScript.</summary>
public record AuthResult(string AccessToken, object User);

/// <summary>Asks for a temporary password by email.</summary>
public record ForgotPasswordRequest([Required, StringLength(256)] string Email);

/// <summary>Finishes a reset: <paramref name="ChangeToken"/> is what signing in with the temporary
/// password returned. <paramref name="RememberMe"/> is the login form's tick, carried through so the
/// session that follows is the kind the user asked for.</summary>
public record CompleteResetRequest(
    [Required, StringLength(512)] string ChangeToken,
    [Required, StringLength(100)] string NewPassword,
    bool RememberMe = false);

/// <summary>What signing in with a temporary password returns instead of a session: the user must
/// choose a new password first, and <paramref name="ChangeToken"/> is the one thing that lets them.</summary>
public record PasswordChangeRequired(bool RequiresPasswordChange, string ChangeToken, DateTime ExpiresAt, object User);

/// <summary>Public sign-up for a new client business (tenant). Creates the organization plus
/// its first administrator account with the basic information needed to get started.</summary>
public record RegisterRequest(
    [Required, StringLength(200, MinimumLength = 2)] string BusinessName,
    [Required, StringLength(100, MinimumLength = 2)] string AdminName,
    [Required, EmailAddress, StringLength(256)] string Email,
    [Required, StringLength(100, MinimumLength = 8)] string Password,
    string? Industry = null,
    string? Phone = null);

[ApiController]
[Route("api/v1/auth")]
public class AuthController : ControllerBase
{
    private readonly IAuthRepository _auth;
    private readonly ITokenService _tokens;
    private readonly IAuditRepository _audit;
    private readonly ITenantProvider _tenant;
    private readonly IHostEnvironment _env;
    private readonly IPasswordResetService _resets;
    private readonly ILoginThrottle _throttle;
    private readonly ILogger<AuthController> _logger;

    /// <summary>Scoped to the auth routes: the browser only ever needs to present the refresh
    /// token when signing in, refreshing or signing out, so it is not attached to every API call.</summary>
    private const string RefreshCookieName = "frontly_rt";
    private const string RefreshCookiePath = "/api/v1/auth";

    /// <summary>Verified against when no account matches, so an unknown email takes as long to
    /// refuse as a wrong password and response time does not reveal who has an account.</summary>
    private static readonly string AbsentUserHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString("N"));

    public AuthController(IAuthRepository auth, ITokenService tokens, IAuditRepository audit,
        ITenantProvider tenant, IHostEnvironment env, IPasswordResetService resets,
        ILoginThrottle throttle, ILogger<AuthController> logger)
    {
        _auth = auth;
        _tokens = tokens;
        _audit = audit;
        _tenant = tenant;
        _env = env;
        _resets = resets;
        _throttle = throttle;
        _logger = logger;
    }

    /// <summary>A new refresh token for the session, not yet stored. Only its hash is ever stored.</summary>
    private Domain.RefreshToken NewRefreshToken(int userId, bool persistent, Guid sessionId) => new()
    {
        UserId = userId,
        Token = _tokens.CreateRefreshToken(),
        ExpiresAt = DateTime.UtcNow.AddDays(_tokens.RefreshTokenDays),
        Persistent = persistent,
        SessionId = sessionId,
    };

    /// <summary>
    /// Hands a refresh token to the browser as an httpOnly cookie.
    ///
    /// <c>Persistent</c> is the "Keep me signed in" choice. It governs the cookie only: without an
    /// Expires the browser drops it when it closes, which is what ends the session on a shared
    /// machine. The stored token still expires on its own schedule either way, so a cookie that
    /// outlives its row is refused rather than honoured.
    /// </summary>
    private void SetRefreshCookie(Domain.RefreshToken token) =>
        Response.Cookies.Append(RefreshCookieName, token.Token, new CookieOptions
        {
            HttpOnly = true,                        // unreadable from JavaScript
            Secure = !_env.IsDevelopment(),         // plain http is only tolerated locally
            SameSite = SameSiteMode.Strict,         // not sent on cross-site requests (CSRF)
            Path = RefreshCookiePath,
            // Omitted entirely when not persistent — a session cookie, gone with the browser.
            Expires = token.Persistent ? token.ExpiresAt : null,
        });

    /// <summary>
    /// Starts a sign-in session: a new session id, its first refresh token (stored, and set as the
    /// cookie) and an access token naming the session. The token row is written before the access
    /// token is returned, so the session is live by the time the token is first used.
    /// </summary>
    private async Task<string> StartSessionAsync(Domain.User user, bool persistent)
    {
        var sessionId = Guid.NewGuid();
        var refresh = NewRefreshToken(user.Id, persistent, sessionId);
        await _auth.StoreRefreshTokenAsync(refresh);
        SetRefreshCookie(refresh);
        return _tokens.CreateAccessToken(user, sessionId);
    }

    private void ClearRefreshCookie() =>
        Response.Cookies.Delete(RefreshCookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = !_env.IsDevelopment(),
            SameSite = SameSiteMode.Strict,
            Path = RefreshCookiePath,
        });

    /// <summary>Cookie first, explicit body second (for non-browser callers).</summary>
    private string? ReadRefreshToken(RefreshRequest? request) =>
        Request.Cookies.TryGetValue(RefreshCookieName, out var cookie) && !string.IsNullOrWhiteSpace(cookie)
            ? cookie
            : request?.RefreshToken;

    // Password guessing is throttled per IP by the "login" policy — without it the only limit
    // is the global 200 req/min bucket, which is ample for an online brute-force attack.
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        if (_throttle.IsLocked(email))
        {
            _logger.LogWarning("Sign-in refused for a locked account, from {Ip}.", ClientIp());
            return StatusCode(StatusCodes.Status429TooManyRequests, ApiResponse<object>.Fail(
                "Too many failed attempts. Wait 15 minutes and try again."));
        }

        var user = await _auth.FindByEmailAsync(email);
        if (user is null)
        {
            BCrypt.Net.BCrypt.Verify(request.Password, AbsentUserHash);
            _throttle.RecordFailure(email);
            _logger.LogWarning("Failed sign-in for an unknown email from {Ip}.", ClientIp());
            return Unauthorized(ApiResponse<object>.Fail("Invalid email or password."));
        }

        // Their own password first. Failing that, the temporary one from a reset email, which
        // signs in only as far as choosing a new password.
        PasswordReset? reset = null;
        if (!BCrypt.Net.BCrypt.Verify(request.Password, user.PasswordHash))
        {
            reset = await _resets.MatchTemporaryPasswordAsync(user, request.Password, ClientIp());
            if (reset is null)
            {
                _throttle.RecordFailure(email);
                _logger.LogWarning("Failed sign-in for user {UserId} from {Ip}.", user.Id, ClientIp());
                await _audit.LogAsync(user.OrganizationId, user.Id, "LoginFailed", ip: ClientIp());
                return Unauthorized(ApiResponse<object>.Fail("Invalid email or password."));
            }
        }

        _throttle.Reset(email);

        // A disabled organization (unpaid subscription, or suspended from the super admin console)
        // must not get a token at all — this is the point where access actually stops.
        if (!await _auth.IsOrganizationActiveAsync(user.OrganizationId))
        {
            await _audit.LogAsync(user.OrganizationId, user.Id, "LoginBlockedAccountDisabled", ip: ClientIp());
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse<object>.Fail(
                "This account has been disabled. Please contact support."));
        }

        if (reset is not null)
        {
            // Spent here, before any new password exists: from this moment the temporary password
            // signs nobody in, whether or not the user goes on to finish.
            var change = await _resets.BeginChangeAsync(reset, user, ClientIp());
            if (change is null)
                return Unauthorized(ApiResponse<object>.Fail("Invalid email or password."));

            return Ok(ApiResponse<PasswordChangeRequired>.Ok(new PasswordChangeRequired(
                true, change.Value.Token, change.Value.ExpiresAt,
                new { user.FullName, user.Email }), "Choose a new password to finish signing in."));
        }

        // They remembered it after all, so a temporary password still in their inbox is withdrawn.
        await _resets.CancelOpenAsync(user);

        var access = await StartSessionAsync(user, request.RememberMe);
        await _audit.LogAsync(user.OrganizationId, user.Id, "Login", ip: ClientIp());

        return Ok(ApiResponse<AuthResult>.Ok(new AuthResult(access, new
        {
            user.Id,
            user.FullName,
            user.Email,
            user.Role,
            user.OrganizationId
        }), "Signed in successfully."));
    }

    /// <summary>
    /// Emails a 10-digit temporary password. The answer is the same whether or not the email has an
    /// account, so this cannot be used to find out who is a customer; the per-IP "login" limit and a
    /// per-account cap (<see cref="PasswordResetService.MaxRequestsPerHour"/>) stop it being used to
    /// flood someone's inbox.
    /// </summary>
    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request)
    {
        await _resets.RequestAsync(request.Email, ClientIp(), Request.Headers.UserAgent.ToString());
        return Ok(ApiResponse<object>.Ok(new { },
            "If that email has an account, a temporary password is on its way. Check your inbox and spam folder."));
    }

    /// <summary>
    /// Sets the new password after a temporary-password sign-in, then signs the user in. Every other
    /// session they had is ended, since whoever caused the reset may have been one of them.
    /// </summary>
    [HttpPost("complete-reset")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> CompleteReset(CompleteResetRequest request)
    {
        var result = await _resets.CompleteAsync(request.ChangeToken, request.NewPassword, ClientIp());
        if (!result.Succeeded)
            return BadRequest(ApiResponse<object>.Fail(result.Error!));

        var user = result.User!;
        if (!await _auth.IsOrganizationActiveAsync(user.OrganizationId))
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse<object>.Fail(
                "Your password was changed, but this account has been disabled. Please contact support."));

        var access = await StartSessionAsync(user, request.RememberMe);
        await _audit.LogAsync(user.OrganizationId, user.Id, "Login", "After password reset", ClientIp());

        return Ok(ApiResponse<AuthResult>.Ok(new AuthResult(access, new
        {
            user.Id,
            user.FullName,
            user.Email,
            user.Role,
            user.OrganizationId
        }), "Password changed. You're signed in."));
    }

    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> Register(RegisterRequest request)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        if (await _auth.EmailExistsAsync(email))
            return Conflict(ApiResponse<object>.Fail("An account with this email already exists."));

        var org = new Domain.Organization
        {
            Name = request.BusinessName.Trim(),
            Industry = request.Industry?.Trim() ?? "",
            Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(),
            Email = email
        };
        var admin = new Domain.User
        {
            FullName = request.AdminName.Trim(),
            Email = email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password),
            Role = Roles.OrgAdmin
        };

        var user = await _auth.RegisterOrganizationAsync(org, admin);
        await _audit.LogAsync(user.OrganizationId, user.Id, "OrganizationRegistered",
            $"Business={org.Name}", ClientIp());

        // Somebody setting their business up is on their own machine and has more to do than sign
        // in again, so sign-up keeps them signed in. They can end it from the login page next time.
        var access = await StartSessionAsync(user, persistent: true);

        return Ok(ApiResponse<AuthResult>.Ok(new AuthResult(access, new
        {
            user.Id,
            user.FullName,
            user.Email,
            user.Role,
            user.OrganizationId
        }), "Account created successfully."));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest? request = null)
    {
        var presented = ReadRefreshToken(request);
        if (string.IsNullOrWhiteSpace(presented))
            return Unauthorized(ApiResponse<object>.Fail("Refresh token is invalid or expired."));

        var stored = await _auth.FindRefreshTokenAsync(presented);
        if (stored is null || stored.ExpiresAt < DateTime.UtcNow)
        {
            ClearRefreshCookie();
            return Unauthorized(ApiResponse<object>.Fail("Refresh token is invalid or expired."));
        }

        // Replay of an already-rotated token means the token leaked (the legitimate client
        // would hold the newer one). Burn the whole family rather than just rejecting this call.
        if (stored.Revoked)
        {
            await _auth.RevokeAllForUserAsync(stored.UserId);
            var owner = await _auth.FindByIdAsync(stored.UserId);
            if (owner is not null)
                await _audit.LogAsync(owner.OrganizationId, owner.Id, "RefreshTokenReuseDetected", ip: ClientIp());
            ClearRefreshCookie();
            return Unauthorized(ApiResponse<object>.Fail("Refresh token is invalid or expired."));
        }

        var user = await _auth.FindByIdAsync(stored.UserId);
        if (user is null)
        {
            ClearRefreshCookie();
            return Unauthorized(ApiResponse<object>.Fail("User no longer exists."));
        }

        // An account disabled mid-session is already refused on every request (SessionCheck); here
        // its remaining refresh tokens are burned too, so nothing is left to renew.
        if (!await _auth.IsOrganizationActiveAsync(user.OrganizationId))
        {
            await _auth.RevokeAllForUserAsync(user.Id);
            ClearRefreshCookie();
            return StatusCode(StatusCodes.Status403Forbidden, ApiResponse<object>.Fail(
                "This account has been disabled. Please contact support."));
        }

        // The rotation stays in the same session, and inherits the original "Keep me signed in"
        // choice: a session the user did not ask to keep must not become a persistent one just
        // because the access token was renewed. A token from before sessions were tracked has no
        // session id, and is given one here.
        var sessionId = stored.SessionId ?? Guid.NewGuid();
        var next = NewRefreshToken(user.Id, stored.Persistent, sessionId);

        // Another request rotated this token between the read above and here. Its response carries
        // the new cookie, so leave the cookie alone and let this caller try again.
        if (!await _auth.RotateRefreshTokenAsync(presented, next))
            return Conflict(ApiResponse<object>.Fail("The session was just renewed. Try again."));

        SetRefreshCookie(next);
        var access = _tokens.CreateAccessToken(user, sessionId);

        return Ok(ApiResponse<AuthResult>.Ok(new AuthResult(access, new
        {
            user.Id, user.FullName, user.Email, user.Role, user.OrganizationId
        })));
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout([FromBody] RefreshRequest? request = null)
    {
        // Ends the whole session the access token belongs to: its refresh tokens are revoked, and
        // the access token itself (and any copy of it) is refused from the next request on.
        if (Guid.TryParse(User.FindFirstValue(TokenService.SessionClaim), out var sessionId))
            await _auth.RevokeSessionAsync(_tenant.UserId, sessionId);

        // The presented cookie as well, for a session begun before sessions were tracked. Only a
        // token that belongs to the caller — otherwise any authenticated user could sign out anyone
        // else whose token they got hold of.
        var presented = ReadRefreshToken(request);
        if (!string.IsNullOrWhiteSpace(presented))
        {
            var stored = await _auth.FindRefreshTokenAsync(presented);
            if (stored is not null && stored.UserId == _tenant.UserId)
                await _auth.RevokeRefreshTokenAsync(presented);
        }

        ClearRefreshCookie();
        return Ok(ApiResponse<object>.Ok(new { }, "Signed out."));
    }

    private string? ClientIp() => HttpContext.Connection.RemoteIpAddress?.ToString();
}
