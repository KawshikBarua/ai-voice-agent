using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Controllers;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services;
using AiReceptionist.Api.Services.Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AiReceptionist.SecurityTests;

/// <summary>
/// Access tokens are tied to a sign-in session and re-checked on every request (SessionCheck), so
/// signing out, a revocation, or a change to the user, their role or their organization takes effect
/// at once rather than when the token expires.
/// </summary>
internal static class SessionTests
{
    private const string Secret = "session-tests-signing-key-0123456789abcdef";
    private const string Issuer = "AiReceptionist";
    private const string Audience = "AiReceptionistClients";

    private static readonly IConfiguration Config = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = Secret, ["Jwt:Issuer"] = Issuer, ["Jwt:Audience"] = Audience,
        })
        .Build();

    private static readonly User Someone = new()
    {
        Id = 42, OrganizationId = 7, Email = "someone@x.test", FullName = "Some One", Role = Roles.OrgAdmin,
    };

    public static async Task RunAsync()
    {
        await OnlyItsOwnAlgorithmIsAccepted();
        await TokenNamesItsSession();
        await EndedSessionIsRefused();
        await TokensWithoutSessionAreRefused();
        await RefreshStaysInSession();
        await RefreshGivesOldSessionsAnId();
        await SignOutEndsSession();
    }

    /// <summary>Reads a token the way the API does: JsonWebTokenHandler with the inbound claim map
    /// on, which turns "sub" into NameIdentifier. The session claim has to survive that.</summary>
    private static async Task<ClaimsPrincipal> ReadAsync(string token)
    {
        var result = await ValidateAsync(token);
        if (!result.IsValid) throw new InvalidOperationException("Test token did not validate.", result.Exception);
        return new ClaimsPrincipal(result.ClaimsIdentity);
    }

    private static string Key => Environment.GetEnvironmentVariable("JWT__SECRET") ?? Secret;

    private static Task<TokenValidationResult> ValidateAsync(string token) =>
        new JsonWebTokenHandler { MapInboundClaims = true }.ValidateTokenAsync(token,
            TokenService.ValidationParameters(Key, Issuer, Audience));

    /// <summary>Algorithm confusion: the token's header is the sender's to write, so it must not
    /// choose how the token is checked.</summary>
    private static async Task OnlyItsOwnAlgorithmIsAccepted()
    {
        var genuine = new TokenService(Config).CreateAccessToken(Someone, Guid.NewGuid());
        var payload = genuine.Split('.')[1];
        string Unsigned(string header) => $"{Base64UrlEncoder.Encode(header)}.{payload}";
        async Task<bool> Refused(string token) => !(await ValidateAsync(token)).IsValid;

        Check.That(!await Refused(genuine), "the API's own access token is accepted");
        Check.That(await Refused(Unsigned("""{"alg":"none","typ":"JWT"}""") + ".") &&
                   await Refused(Unsigned("""{"alg":"none","typ":"JWT"}""") + "." + genuine.Split('.')[2]),
            "an unsigned (alg none) token is refused");

        using var rsa = RSA.Create(2048);
        var rs256 = Unsigned("""{"alg":"RS256","typ":"JWT"}""");
        Check.That(await Refused($"{rs256}.{Base64UrlEncoder.Encode(rsa.SignData(Encoding.ASCII.GetBytes(rs256), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}"),
            "a token signed with someone's own RSA key is refused");

        // Signed with the real secret, so only the list of accepted algorithms can refuse it.
        var hs512 = Unsigned("""{"alg":"HS512","typ":"JWT"}""");
        Check.That(await Refused($"{hs512}.{Base64UrlEncoder.Encode(HMACSHA512.HashData(Encoding.UTF8.GetBytes(Key), Encoding.ASCII.GetBytes(hs512)))}"),
            "any algorithm but HS256 is refused, even with the right secret");
    }

    private static string? SessionOf(ClaimsPrincipal principal) => principal.FindFirstValue(TokenService.SessionClaim);

    private static async Task TokenNamesItsSession()
    {
        var session = Guid.NewGuid();
        var principal = await ReadAsync(new TokenService(Config).CreateAccessToken(Someone, session));

        var (auth, fake) = Fake.Of<IAuthRepository>();
        fake.Answers["IsSessionLiveAsync"] = _ => Task.FromResult(true);
        Check.That(await SessionCheck.RefusalAsync(principal, auth) is null, "a token whose session is live is honoured");

        var asked = fake.Calls.SingleOrDefault(c => c.Method == "IsSessionLiveAsync").Args;
        Check.That(asked is not null && (int)asked[0]! == 42 && (int)asked[1]! == 7 &&
                   (string)asked[2]! == Roles.OrgAdmin && (Guid)asked[3]! == session,
            "the check asks about the token's own user, organization, role and session");
    }

    private static async Task EndedSessionIsRefused()
    {
        var principal = await ReadAsync(new TokenService(Config).CreateAccessToken(Someone, Guid.NewGuid()));
        var (auth, fake) = Fake.Of<IAuthRepository>();
        fake.Answers["IsSessionLiveAsync"] = _ => Task.FromResult(false);
        Check.That(await SessionCheck.RefusalAsync(principal, auth) is not null,
            "an unexpired token is refused once its session ends or its user, role or organization changes");
    }

    private static async Task TokensWithoutSessionAreRefused()
    {
        var (auth, fake) = Fake.Of<IAuthRepository>();
        fake.Answers["IsSessionLiveAsync"] = _ => Task.FromResult(true);

        var old = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "42"), new Claim("orgId", "7"), new Claim(ClaimTypes.Role, Roles.OrgAdmin),
        ], "Bearer"));
        Check.That(await SessionCheck.RefusalAsync(old, auth) is not null, "a token issued before sessions were tracked is refused");

        var nobody = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(TokenService.SessionClaim, Guid.NewGuid().ToString())], "Bearer"));
        Check.That(await SessionCheck.RefusalAsync(nobody, auth) is not null, "a token that names no user is refused");
        Check.That(fake.Calls.Count == 0, "neither reaches the database");
    }

    private static (AuthController Controller, Fake Auth) Controller(RefreshToken stored, ClaimsPrincipal? user = null)
    {
        var (auth, fake) = Fake.Of<IAuthRepository>();
        fake.Answers["FindRefreshTokenAsync"] = _ => Task.FromResult<RefreshToken?>(stored);
        fake.Answers["FindByIdAsync"] = _ => Task.FromResult<User?>(Someone);
        fake.Answers["IsOrganizationActiveAsync"] = _ => Task.FromResult(true);
        fake.Answers["RotateRefreshTokenAsync"] = _ => Task.FromResult(true);
        var (tenant, tenantFake) = Fake.Of<ITenantProvider>();
        tenantFake.Answers["get_UserId"] = _ => Someone.Id;

        var controller = new AuthController(auth, new TokenService(Config), Fake.Of<IAuditRepository>().Instance,
            tenant, Fake.Of<IHostEnvironment>().Instance, Fake.Of<IPasswordResetService>().Instance,
            Fake.Of<ILoginThrottle>().Instance, NullLogger<AuthController>.Instance);
        var http = new DefaultHttpContext();
        if (user is not null) http.User = user;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return (controller, fake);
    }

    private static RefreshToken Stored(Guid? session) => new()
    {
        Id = 1, UserId = Someone.Id, Token = "stored-hash", ExpiresAt = DateTime.UtcNow.AddDays(1), SessionId = session,
    };

    /// <summary>The access token from a refresh response, read back, and the token it was rotated to.</summary>
    private static async Task<(ClaimsPrincipal? Access, RefreshToken? Next, Fake Auth)> RefreshAsync(Guid? session)
    {
        var (controller, fake) = Controller(Stored(session));
        var result = await controller.Refresh(new RefreshRequest("presented-token"));
        var token = ((result as OkObjectResult)?.Value as ApiResponse<AuthResult>)?.Data?.AccessToken;
        var next = fake.Calls.SingleOrDefault(c => c.Method == "RotateRefreshTokenAsync").Args?[1] as RefreshToken;
        return (token is null ? null : await ReadAsync(token), next, fake);
    }

    private static async Task RefreshStaysInSession()
    {
        var session = Guid.NewGuid();
        var (access, next, fake) = await RefreshAsync(session);
        Check.That(next?.SessionId == session && SessionOf(access!) == session.ToString(),
            "a refresh keeps the session: the new refresh token and access token both carry it");
        Check.That(!fake.Calls.Any(c => c.Method is "RevokeRefreshTokenAsync" or "StoreRefreshTokenAsync"),
            "the old token is revoked and the new one stored in one step, leaving no moment without a live token");
    }

    private static async Task RefreshGivesOldSessionsAnId()
    {
        var (access, next, _) = await RefreshAsync(null);
        Check.That(next?.SessionId is { } id && id != Guid.Empty && SessionOf(access!) == id.ToString(),
            "a refresh token from before sessions were tracked is given a session, named in the new access token");
    }

    private static async Task SignOutEndsSession()
    {
        var session = Guid.NewGuid();
        var principal = await ReadAsync(new TokenService(Config).CreateAccessToken(Someone, session));
        var (controller, fake) = Controller(Stored(session), principal);
        await controller.Logout();
        var ended = fake.Calls.SingleOrDefault(c => c.Method == "RevokeSessionAsync").Args;
        Check.That(ended is not null && (int)ended[0]! == Someone.Id && (Guid)ended[1]! == session,
            "signing out ends the whole session the access token belongs to");
    }
}
