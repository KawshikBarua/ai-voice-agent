using System.Security.Claims;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Services;

namespace AiReceptionist.Api.Common;

/// <summary>
/// The test every access token passes on every request, after its signature and expiry.
///
/// An access token is a promise made when it was issued, good for fifteen minutes. Without this
/// check, signing out, a password reset, a revoked session or a suspended organization only took
/// effect when that promise ran out. Here the token's session, user, role and organization are
/// read back from the database instead, so each of those takes effect on the very next request.
/// A refused token is answered 401, which sends the web app to refresh: that succeeds for a
/// session that is still live (a role change comes back with the new role) and signs the user out
/// for one that is not.
/// </summary>
public static class SessionCheck
{
    /// <summary>Null when the token may be honoured, otherwise why not (for the log).</summary>
    public static async Task<string?> RefusalAsync(ClaimsPrincipal principal, IAuthRepository auth)
    {
        if (!int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
            !int.TryParse(principal.FindFirstValue("orgId"), out var orgId) ||
            principal.FindFirstValue(ClaimTypes.Role) is not { Length: > 0 } role)
            return "The token does not name a user.";

        // Tokens issued before sessions were tracked carry none. They are refused rather than let
        // through unchecked; the web app's refresh replaces them, once, without the user noticing.
        if (!Guid.TryParse(principal.FindFirstValue(TokenService.SessionClaim), out var sessionId))
            return "The token names no session.";

        return await auth.IsSessionLiveAsync(userId, orgId, role, sessionId)
            ? null
            : "The session has ended, or the user, their role or their organization has changed.";
    }
}
