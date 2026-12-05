using AiReceptionist.SuperAdmin.Data.Repositories;
using AiReceptionist.SuperAdmin.Models;
using AiReceptionist.SuperAdmin.Services;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.SuperAdmin.Controllers;

/// <summary>
/// LiveKit is wired up here and nowhere else: tenants have no access to the credentials or to
/// agent creation. Each organization is either not connected — in which case the only available
/// action is Connect — or connected, after which the admin may only Re-sync or Disconnect.
/// </summary>
[Route("livekit")]
public class LiveKitController : PlatformControllerBase
{
    private readonly IPlatformApiClient _api;
    private readonly IOrganizationRepository _organizations;
    private readonly ILogger<LiveKitController> _logger;

    public LiveKitController(IPlatformApiClient api, IOrganizationRepository organizations,
        ILogger<LiveKitController> logger)
    {
        _api = api;
        _organizations = organizations;
        _logger = logger;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        ViewBag.Connection = await _api.GetLiveKitConnectionAsync();
        return View(await _organizations.ListAsync());
    }

    [HttpPost("connection")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveConnection(LiveKitConnectionInput input)
    {
        var (ok, message) = await _api.UpdateLiveKitConnectionAsync(input);
        if (ok) _logger.LogInformation("Super admin {UserId} updated the LiveKit connection.", CurrentUserId);
        Report(ok, message);
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Sets the language model every tenant's agent answers with. Platform-wide and set here
    /// only: the tenant app neither shows nor changes it. Nothing else on the connection is touched,
    /// because every other field is sent blank, which the API reads as "keep".</summary>
    [HttpPost("model")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveModel(string? llm)
    {
        var id = llm?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            Warn("Choose a language model.");
            return RedirectToAction(nameof(Index));
        }

        var (ok, message) = await _api.UpdateLiveKitConnectionAsync(new LiveKitConnectionInput { Llm = id });
        if (ok)
        {
            _logger.LogInformation("Super admin {UserId} set the language model to {Model}.", CurrentUserId, id);
            Notify($"Language model set to {id}. Every call that starts from now uses it; a call already " +
                   "in progress finishes on the model it started with. Make a test call to hear it.");
        }
        else
        {
            Warn(message);
        }

        return RedirectToAction(nameof(Index));
    }

    /// <summary>Sets the tenant's transfer number and the number its AI answers. Both are read-only
    /// in the tenant app: the number dialled decides whose call it is on the shared LiveKit project,
    /// so letting tenants edit it would let one take another's calls.</summary>
    [HttpPost("{orgId:int}/numbers")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveNumbers(int orgId, AgentNumbersInput input)
    {
        var organization = await _organizations.GetAsync(orgId);
        if (organization is null) return NotFound();

        input.OrganizationId = orgId;
        var (ok, synced, message) = await _api.UpdateNumbersAsync(input);
        if (ok)
            _logger.LogInformation("Super admin {UserId} changed the phone numbers for organization {OrgId}.",
                CurrentUserId, orgId);

        // A connected tenant whose numbers were stored but could not be routed is a warning, not a
        // success: the console would show the new numbers while calls still go nowhere, and that is
        // exactly the state an operator must not mistake for "done". An unconnected tenant has nothing
        // to route, so storing the numbers is the whole job there.
        Report(ok && (synced || !organization.IsAgentConnected), $"{organization.Name}: {message}");
        return RedirectToAction("Details", "Organizations", new { id = orgId });
    }

    /// <summary>First-time connect. Refused when an agent already exists so a second agent can
    /// never be created for the same tenant by double-submitting the form.</summary>
    [HttpPost("{orgId:int}/connect")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Connect(int orgId, string? returnTo) =>
        SyncAsync(orgId, returnTo, mustAlreadyBeConnected: false);

    /// <summary>Checks the connection and routes the phone number again. Nothing is created, so
    /// re-syncing as often as you like costs nothing.</summary>
    [HttpPost("{orgId:int}/resync")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Resync(int orgId, string? returnTo) =>
        SyncAsync(orgId, returnTo, mustAlreadyBeConnected: true);

    /// <summary>Opens a browser call with this organization's agent, in the tab the button opened.</summary>
    [HttpPost("{orgId:int}/test-call")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TestCall(int orgId, string? returnTo)
    {
        var (joinUrl, problem) = await _api.CreateTestCallAsync(orgId);
        if (joinUrl is not null) return Redirect(joinUrl);

        Warn(problem ?? "Could not start a test call.");
        return Back(orgId, returnTo);
    }

    [HttpPost("{orgId:int}/disconnect")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Disconnect(int orgId, string? returnTo)
    {
        var organization = await _organizations.GetAsync(orgId);
        if (organization is null) return NotFound();

        if (!organization.IsAgentConnected)
        {
            Warn($"{organization.Name} has no agent to disconnect.");
            return Back(orgId, returnTo);
        }

        var (ok, message) = await _api.DisconnectAgentAsync(orgId);
        if (ok)
        {
            _logger.LogInformation("Super admin {UserId} disconnected the agent for organization {OrgId}.",
                CurrentUserId, orgId);
            Notify($"{organization.Name} disconnected. Its agent no longer answers, and a caller is told " +
                   "the number is not in service. Connecting again brings it straight back.");
        }
        else
        {
            Warn(message);
        }

        return Back(orgId, returnTo);
    }

    private async Task<IActionResult> SyncAsync(int orgId, string? returnTo, bool mustAlreadyBeConnected)
    {
        var organization = await _organizations.GetAsync(orgId);
        if (organization is null) return NotFound();

        // The two entry points are deliberately not interchangeable: Connect creates the agent,
        // Re-sync checks the one that exists. Checking here (not only in the view) is what makes
        // "once configured, only disconnect or re-sync" an actual rule.
        if (mustAlreadyBeConnected && !organization.IsAgentConnected)
        {
            Warn($"{organization.Name} is not connected yet — use Connect.");
            return Back(orgId, returnTo);
        }
        if (!mustAlreadyBeConnected && organization.IsAgentConnected)
        {
            Warn($"{organization.Name} is already connected. Use Re-sync to check it.");
            return Back(orgId, returnTo);
        }

        // Both carry the single orgId this form was submitted for — no other organization is read,
        // synced or touched.
        var outcome = await _api.SyncAgentAsync(orgId, fresh: !mustAlreadyBeConnected);
        if (!outcome.Success)
        {
            Warn($"{organization.Name}: {outcome.Message ?? "Sync failed."}");
            return Back(orgId, returnTo);
        }

        _logger.LogInformation("Super admin {UserId} synced organization {OrgId} (agent {AgentId}).",
            CurrentUserId, orgId, outcome.AgentId);

        var verb = mustAlreadyBeConnected ? "re-synced" : "connected";
        var message = $"{organization.Name} {verb} successfully (agent {outcome.AgentId}).";

        if (!string.IsNullOrWhiteSpace(outcome.PhoneWarning))
        {
            // The agent is live either way — a number that did not route is not a failed sync.
            Warn($"{message} {outcome.PhoneWarning}");
            return Back(orgId, returnTo);
        }

        Notify(message);
        return Back(orgId, returnTo);
    }

    private IActionResult Back(int orgId, string? returnTo) =>
        string.Equals(returnTo, "details", StringComparison.OrdinalIgnoreCase)
            ? RedirectToAction("Details", "Organizations", new { id = orgId })
            : RedirectToAction(nameof(Index));
}
