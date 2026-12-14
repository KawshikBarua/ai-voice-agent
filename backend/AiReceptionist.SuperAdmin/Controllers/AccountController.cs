using System.Security.Claims;
using AiReceptionist.SuperAdmin.Data.Repositories;
using AiReceptionist.SuperAdmin.Models;
using AiReceptionist.SuperAdmin.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AiReceptionist.SuperAdmin.Controllers;

[Route("account")]
public class AccountController : Controller
{
    /// <summary>Rate limiting policy for sign-in attempts; configured in Program.cs.</summary>
    public const string LoginPolicy = "console-login";

    private readonly IPlatformAuthRepository _auth;
    private readonly ILogger<AccountController> _logger;

    private readonly ConsoleMfa _mfa;
    private readonly ConsoleSessions _sessions;

    public AccountController(IPlatformAuthRepository auth, ILogger<AccountController> logger, ConsoleMfa mfa,
        ConsoleSessions sessions)
    {
        _mfa = mfa;
        _sessions = sessions;
        _auth = auth;
        _logger = logger;
    }

    [AllowAnonymous]
    [HttpGet("login")]
    public IActionResult Login(string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        return View(new LoginInput());
    }

    [AllowAnonymous]
    [HttpPost("login")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(LoginPolicy)]
    public async Task<IActionResult> Login(LoginInput input, string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;

        var user = await _auth.FindSuperAdminByEmailAsync(input.Email?.Trim() ?? "");

        // One message for "no such account", "not a super admin" and "wrong password": telling
        // them apart would let anyone enumerate which addresses are platform operators.
        // The code is checked only after the password, and fails with the same message.
        if (user is null || !Verify(input.Password, user.PasswordHash) ||
            !_mfa.Verify(user.Id, input.Code, DateTimeOffset.UtcNow))
        {
            _logger.LogWarning("Failed super admin sign-in for {Email} from {Ip}.",
                input.Email, HttpContext.Connection.RemoteIpAddress);
            ModelState.AddModelError(string.Empty, _mfa.Enabled ? "Incorrect email, password or code." : "Incorrect email or password.");
            return View(input);
        }

        // Signing in again replaces this browser's earlier sign-in rather than leaving it live.
        EndSession();
        var session = _sessions.Start(user.Id, user.PasswordHash, DateTimeOffset.UtcNow);

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.FullName),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Role, "SuperAdmin"),
            new Claim(ConsoleSessions.Claim, session),
        ], CookieAuthenticationDefaults.AuthenticationScheme);

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity));

        _logger.LogInformation("Super admin {Email} signed in.", user.Email);

        // Only ever bounce to a path on this site — an absolute returnUrl would turn the login
        // form into an open redirect.
        return Url.IsLocalUrl(returnUrl) ? Redirect(returnUrl!) : RedirectToAction("Index", "Dashboard");
    }

    [HttpPost("logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        // Dropping the cookie only affects this browser; ending the session stops any copy of it too.
        EndSession();
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Login));
    }

    private void EndSession() => _sessions.End(User.FindFirstValue(ConsoleSessions.Claim));

    /// <summary>A stored hash from an unexpected format throws rather than returning false, which
    /// would surface as a 500 on the login form instead of a failed sign-in.</summary>
    private static bool Verify(string? password, string hash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(hash)) return false;
        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch (BCrypt.Net.SaltParseException)
        {
            return false;
        }
    }
}
