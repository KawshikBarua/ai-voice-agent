namespace AiReceptionist.Api.Common;

/// <summary>
/// A per-tenant switch held in configuration: empty for nobody, "*" for everybody, or organization
/// ids separated by commas. Used to move tenants across one at a time — onto Retell's conversation
/// flows, and onto the LiveKit agent — and read on every use, so a tenant moves without a restart.
/// </summary>
public static class OrgList
{
    public static bool Contains(string? setting, int orgId)
    {
        setting = setting?.Trim();
        if (string.IsNullOrEmpty(setting)) return false;
        if (setting == "*") return true;

        return setting.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(part => int.TryParse(part, out var id) && id == orgId);
    }

    /// <summary>Whether this tenant's phone calls are answered by the LiveKit agent rather than
    /// Retell's (VoiceAgent:LiveKitOrgs). Retell then leaves the tenant's number alone, so the two
    /// platforms never claim the same number.</summary>
    public static bool AnsweredByLiveKit(IConfiguration config, int orgId) =>
        Contains(config["VoiceAgent:LiveKitOrgs"], orgId);
}
