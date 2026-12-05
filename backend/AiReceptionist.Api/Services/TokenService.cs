using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AiReceptionist.Api.Domain;
using Microsoft.IdentityModel.Tokens;

namespace AiReceptionist.Api.Services;

public interface ITokenService
{
    /// <summary>A signed access token for <paramref name="user"/>, naming the sign-in session it
    /// belongs to. The API refuses it as soon as that session ends (see SessionCheck), whatever its
    /// expiry says.</summary>
    string CreateAccessToken(User user, Guid sessionId);
    string CreateRefreshToken();
    int AccessTokenMinutes { get; }
    int RefreshTokenDays { get; }
}

public class TokenService : ITokenService
{
    /// <summary>The access token's sign-in session (RefreshToken.SessionId). A name of its own rather
    /// than the registered "sid", which the JWT handler would remap to another claim type on the way in.</summary>
    public const string SessionClaim = "session";

    private readonly IConfiguration _config;
    public TokenService(IConfiguration config) => _config = config;

    public int AccessTokenMinutes => _config.GetValue("Jwt:AccessTokenMinutes", 15);
    public int RefreshTokenDays => _config.GetValue("Jwt:RefreshTokenDays", 7);

    public string CreateAccessToken(User user, Guid sessionId)
    {
        var secret = Environment.GetEnvironmentVariable("JWT__SECRET") ?? _config["Jwt:Secret"]!;
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, user.Email),
            new Claim("name", user.FullName),
            new Claim("orgId", user.OrganizationId.ToString()),
            new Claim(ClaimTypes.Role, user.Role),
            new Claim(SessionClaim, sessionId.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        var token = new JwtSecurityToken(
            issuer: _config["Jwt:Issuer"],
            audience: _config["Jwt:Audience"],
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(AccessTokenMinutes),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public string CreateRefreshToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
}
