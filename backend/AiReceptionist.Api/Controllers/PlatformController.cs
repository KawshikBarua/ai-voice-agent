using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.Api.Controllers;

/// <summary>Blank fields keep what is stored. <paramref name="Llm"/> is the language model every
/// tenant's agent answers with: one of Shared/AgentLanguageModels.cs.</summary>
public record PlatformLiveKitConnectionRequest(
    string? Url, string? ApiKey, string? ApiSecret, string? DefaultVoiceId, string? Llm = null);

/// <summary>The two numbers only the platform operator may set: the number that routes
/// inbound calls to this tenant's agent, and the number a cold transfer dials.</summary>
public record PlatformNumbersRequest(string? TransferNumber, string? PhoneNumber);

/// <summary>The editable wording of the agent prompt. A blank (or default-identical) section is
/// stored as null so it keeps tracking the built-in default rather than freezing today's text.</summary>
public record PlatformPromptTemplateRequest(
    string? Persona,
    string? CoreRules,
    string? TriageState,
    string? SchedulingState,
    string? FieldSchedulingState,
    string? BookingState,
    string? ExistingBookingState,
    bool? ResetToDefaults);

/// <summary>
/// Platform administration, driven by the separate super admin console
/// (AiReceptionist.SuperAdmin) and authenticated with a shared key rather than a tenant JWT.
///
/// Connecting an agent lives here rather than in the console because it depends on the
/// generated final prompt, the live-call tool definitions and the webhook URLs — all of which
/// this API already owns and re-syncs in the background when a tenant edits their knowledge
/// base. Keeping one implementation is what stops the console and the background worker from
/// drifting into producing two different agents.
/// </summary>
[ApiController]
[Route("api/v1/platform")]
[PlatformKey]
public class PlatformController : ControllerBase
{
    private readonly ILiveKitService _liveKit;
    private readonly ISettingsRepository _settings;
    private readonly ILiveKitConnectionRepository _connection;
    private readonly IPromptTemplateRepository _promptTemplate;
    private readonly IPromptBuilderService _prompts;
    private readonly IAuditRepository _audit;
    private readonly IConfiguration _config;
    private readonly ILogger<PlatformController> _logger;

    public PlatformController(ILiveKitService liveKit, ISettingsRepository settings,
        ILiveKitConnectionRepository connection, IPromptTemplateRepository promptTemplate,
        IPromptBuilderService prompts, IAuditRepository audit,
        IConfiguration config, ILogger<PlatformController> logger)
    {
        _liveKit = liveKit;
        _settings = settings;
        _connection = connection;
        _promptTemplate = promptTemplate;
        _prompts = prompts;
        _audit = audit;
        _config = config;
        _logger = logger;
    }

    // ---------- system prompt ----------

    /// <summary>The platform-wide prompt wording: what is in force, alongside the built-in defaults
    /// so the console can show which sections have actually been changed and offer to restore them.</summary>
    [HttpGet("prompt-template")]
    public async Task<IActionResult> GetPromptTemplate()
    {
        var stored = await _promptTemplate.GetAsync();
        var effective = await _promptTemplate.GetEffectiveAsync();

        var customised = new List<string>();
        if (!string.IsNullOrWhiteSpace(stored?.Persona)) customised.Add("How the agent talks");
        if (!string.IsNullOrWhiteSpace(stored?.CoreRules)) customised.Add("Rules it never breaks");
        if (!string.IsNullOrWhiteSpace(stored?.TriageState)) customised.Add("Finding out what they need");
        if (!string.IsNullOrWhiteSpace(stored?.SchedulingState)) customised.Add("Finding a time (on premises)");
        if (!string.IsNullOrWhiteSpace(stored?.FieldSchedulingState)) customised.Add("Finding a time (on site)");
        if (!string.IsNullOrWhiteSpace(stored?.BookingState)) customised.Add("Taking the booking");
        if (!string.IsNullOrWhiteSpace(stored?.ExistingBookingState)) customised.Add("An existing appointment");

        return Ok(ApiResponse<object>.Ok(new
        {
            effective.Persona,
            effective.CoreRules,
            effective.TriageState,
            effective.SchedulingState,
            effective.FieldSchedulingState,
            effective.BookingState,
            effective.ExistingBookingState,
            effective.ModifiedAt,
            customisedSections = customised,
            defaults = new
            {
                Persona = PromptDefaults.Persona,
                CoreRules = PromptDefaults.CoreRules,
                TriageState = PromptDefaults.TriageState,
                SchedulingState = PromptDefaults.SchedulingState,
                FieldSchedulingState = PromptDefaults.FieldSchedulingState,
                BookingState = PromptDefaults.BookingState,
                ExistingBookingState = PromptDefaults.ExistingBookingState,
            },
        }));
    }

    /// <summary>
    /// Rewrites the prompt for the whole platform.
    ///
    /// The agent reads a tenant's whole call as each one starts, so saving here changes what every
    /// connected agent says from its very next call. The operator is told that in the reply.
    /// </summary>
    [HttpPut("prompt-template")]
    public async Task<IActionResult> UpdatePromptTemplate(PlatformPromptTemplateRequest request)
    {
        var reset = request.ResetToDefaults == true;

        var template = new Domain.PromptTemplate
        {
            Persona = reset ? null : Override(request.Persona, PromptDefaults.Persona),
            CoreRules = reset ? null : Override(request.CoreRules, PromptDefaults.CoreRules),
            TriageState = reset ? null : Override(request.TriageState, PromptDefaults.TriageState),
            SchedulingState = reset ? null : Override(request.SchedulingState, PromptDefaults.SchedulingState),
            FieldSchedulingState = reset ? null : Override(request.FieldSchedulingState, PromptDefaults.FieldSchedulingState),
            BookingState = reset ? null : Override(request.BookingState, PromptDefaults.BookingState),
            ExistingBookingState = reset ? null : Override(request.ExistingBookingState, PromptDefaults.ExistingBookingState),
        };

        await _promptTemplate.UpsertAsync(template, userId: null);

        var connected = (await _settings.GetConnectedOrganizationIdsAsync()).ToList();

        _logger.LogInformation(
            "Platform prompt template {Action} from the super admin console. {Count} connected agent(s) " +
            "use it from their next call.",
            reset ? "reset to defaults" : "updated", connected.Count);

        var what = reset ? "Prompt restored to the platform defaults." : "Prompt saved.";
        var howMany = connected.Count switch
        {
            0 => "No agents are connected yet, so it will apply the first time one is.",
            1 => "The one connected agent uses it from its next call.",
            _ => $"All {connected.Count} connected agents use it from their next call.",
        };

        return Ok(ApiResponse<object>.Ok(new { connectedAgents = connected.Count }, $"{what} {howMany}"));
    }

    /// <summary>The final prompt one tenant's agent will actually receive — the general prompt and every
    /// state, with that tenant's industry, hours, closures and numbers filled in. The console shows it
    /// read-only: prompt changes are easy to get wrong in the abstract and obvious in the concrete.</summary>
    [HttpGet("prompt-template/preview/{orgId:int}")]
    public async Task<IActionResult> PreviewPrompt(int orgId)
    {
        var org = await _settings.GetOrganizationAsync(orgId);
        if (org is null) return NotFound(ApiResponse<object>.Fail("Unknown organization."));

        return Ok(ApiResponse<object>.Ok(new
        {
            organizationId = orgId,
            organizationName = org.Name,
            prompt = (await _prompts.BuildAgentPromptAsync(orgId)).Render(),
        }));
    }

    /// <summary>Blank, or word-for-word the default, means "keep following the default" — stored as
    /// null so a later improvement to the built-in text still reaches this platform.</summary>
    private static string? Override(string? value, string @default)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed == @default.Trim() ? null : trimmed;
    }

    /// <summary>The platform-wide LiveKit connection. The key and secret are never returned in full —
    /// only whether each is set and the key's last four characters.</summary>
    [HttpGet("livekit/connection")]
    public async Task<IActionResult> GetLiveKitConnection()
    {
        var stored = await _connection.GetAsync();
        var effective = await _connection.GetEffectiveAsync();

        return Ok(ApiResponse<object>.Ok(new
        {
            url = effective.Url,
            configured = effective.IsConfigured,
            apiKeyPreview = Mask(effective.ApiKey),
            apiSecretConfigured = !string.IsNullOrWhiteSpace(effective.ApiSecret),
            defaultVoiceId = effective.DefaultVoiceId,
            llm = effective.Llm,
            // Set in appsettings (LiveKit:Stt / LiveKit:Tts), shown in the console for reference.
            stt = _config["LiveKit:Stt"] ?? "deepgram/nova-3",
            tts = _config["LiveKit:Tts"] ?? "google/gemini-3.8-flash-lite-tts",
            modifiedAt = effective.ModifiedAt,
            // A key coming from appsettings cannot be rotated from the console, which is worth
            // surfacing rather than leaving the operator to wonder why saving appears to do nothing.
            keySource = !string.IsNullOrWhiteSpace(stored?.ApiKey) ? "database"
                : !string.IsNullOrWhiteSpace(_config["LiveKit:ApiKey"]) ? "configuration"
                : null,
        }));
    }

    [HttpPut("livekit/connection")]
    public async Task<IActionResult> UpdateLiveKitConnection(PlatformLiveKitConnectionRequest request)
    {
        var existing = await _connection.GetAsync();
        var llmBefore = (await _connection.GetEffectiveAsync()).Llm;

        // The model only changes when one is asked for. The model already in force is accepted even if
        // it is not on the list (the bare google/gemini-3-flash of LiveKit:Llm is not), and is left as
        // it is stored, so saving the console's form unchanged never pins a configuration value.
        var llm = existing?.Llm;
        var requestedLlm = request.Llm?.Trim();
        if (!string.IsNullOrEmpty(requestedLlm) && !requestedLlm.Equals(llmBefore, StringComparison.OrdinalIgnoreCase))
        {
            var model = AgentLanguageModels.Find(requestedLlm);
            if (model is null || model.IsRetiredOn(AgentLanguageModels.Today))
                return BadRequest(ApiResponse<object>.Fail(
                    $"{requestedLlm} is not a language model LiveKit Inference serves. Choose one from the list."));
            llm = model.Id;
        }

        var updated = new Domain.LiveKitConnection
        {
            Url = string.IsNullOrWhiteSpace(request.Url) ? existing?.Url : request.Url.Trim(),
            // Blank = keep the one already stored, so the URL can be edited without the operator
            // having to re-enter (and therefore re-handle) the secret.
            ApiKey = string.IsNullOrWhiteSpace(request.ApiKey) ? existing?.ApiKey : request.ApiKey.Trim(),
            ApiSecret = string.IsNullOrWhiteSpace(request.ApiSecret) ? existing?.ApiSecret : request.ApiSecret.Trim(),
            DefaultVoiceId = AgentVoices.Resolve(request.DefaultVoiceId ?? existing?.DefaultVoiceId),
            Llm = llm,
        };

        await _connection.UpsertAsync(updated, userId: null);
        _logger.LogInformation("Platform LiveKit connection updated from the super admin console.");

        var llmAfter = (await _connection.GetEffectiveAsync()).Llm;
        if (!string.Equals(llmBefore, llmAfter, StringComparison.OrdinalIgnoreCase))
            _logger.LogInformation("Platform language model changed from {From} to {To} in the super admin console.",
                llmBefore, llmAfter);

        return Ok(ApiResponse<object>.Ok(new
        {
            url = updated.Url,
            configured = updated.IsConfigured,
            apiKeyPreview = Mask(updated.ApiKey),
            apiSecretConfigured = !string.IsNullOrWhiteSpace(updated.ApiSecret),
            defaultVoiceId = updated.DefaultVoiceId,
            llm = llmAfter,
            keySource = "database",
        }, "LiveKit connection updated. Give the agent worker the same keys if they changed."));
    }

    /// <summary>Connects one tenant's agent (the console's Connect, with <paramref name="fresh"/>) or
    /// re-checks one that is connected (Re-sync): see <see cref="ILiveKitService.SyncAgentAsync"/>.
    /// Either way this touches one organization: the id in the route and nothing else.</summary>
    [HttpPost("livekit/{orgId:int}/sync")]
    public async Task<IActionResult> SyncAgent(int orgId, [FromQuery] bool fresh = false)
    {
        if (await _settings.GetOrganizationAsync(orgId) is null)
            return NotFound(ApiResponse<object>.Fail("Unknown organization."));

        var result = await _liveKit.SyncAgentAsync(orgId);
        if (!result.Success)
            return BadRequest(ApiResponse<object>.Fail(result.Error ?? "LiveKit sync failed."));

        await _audit.LogAsync(orgId, null, fresh ? "AgentConnected" : "AgentSynced",
            $"AgentId={result.AgentId} (platform console)");

        return Ok(ApiResponse<object>.Ok(new
        {
            agentId = result.AgentId,
            phoneNumber = result.PhoneNumber,
            phoneWarning = result.PhoneWarning,
        }, "Agent synced."));
    }

    /// <summary>
    /// Sets the tenant's transfer number and the number its AI answers. Both are platform property: the
    /// number dialled decides whose call it is on the shared LiveKit project, and the transfer number is
    /// dialled when the agent hands a live caller to a human.
    ///
    /// A connected tenant is re-synced immediately, because a new number has to be routed to the agent —
    /// saving without that would look like it worked while inbound calls carried on going nowhere.
    /// </summary>
    [HttpPut("livekit/{orgId:int}/numbers")]
    public async Task<IActionResult> UpdateNumbers(int orgId, PlatformNumbersRequest request)
    {
        var org = await _settings.GetOrganizationAsync(orgId);
        if (org is null)
            return NotFound(ApiResponse<object>.Fail("Unknown organization."));

        var agent = await _settings.GetAgentConfigAsync(orgId);
        if (agent is null)
            return NotFound(ApiResponse<object>.Fail(
                "This organization has no agent configuration yet. Connect it first."));

        // Both numbers reach an external API, so they are parsed strictly rather than stripped of stray
        // characters: "+15551234567?x=1" must be rejected, not quietly turned into a different
        // valid-looking number.
        var transfer = request.TransferNumber?.Trim();
        if (string.IsNullOrEmpty(transfer))
        {
            agent.TransferNumber = null;
        }
        else
        {
            var e164 = PhoneUtil.ToE164(transfer);
            if (e164 is null)
                return BadRequest(ApiResponse<object>.Fail(
                    "Enter the transfer number in international format, e.g. +15551234567."));
            agent.TransferNumber = e164;
        }

        var phone = request.PhoneNumber?.Trim();
        if (string.IsNullOrEmpty(phone))
        {
            agent.PhoneNumber = null;
        }
        else
        {
            var e164 = PhoneUtil.ToE164(phone);
            if (e164 is null)
                return BadRequest(ApiResponse<object>.Fail(
                    "Enter the phone number in international format, e.g. +15551234567."));

            // One project serves every tenant, so a number can only answer for one of them.
            if (await _settings.FindOrganizationByPhoneNumberAsync(e164, orgId) is not null)
                return BadRequest(ApiResponse<object>.Fail(
                    "That phone number is already assigned to another organization."));

            await _settings.ReleasePhoneNumberFromHiddenOrganizationsAsync(e164);
            agent.PhoneNumber = e164;
        }

        try
        {
            await _settings.UpsertAgentConfigAsync(agent);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
        {
            // UX_AgentConfig_PhoneNumber: the check above is a read, so two saves at the same moment
            // can both pass it. The index decides, and this one lost.
            return BadRequest(ApiResponse<object>.Fail(
                "That phone number is already assigned to another organization."));
        }

        await _audit.LogAsync(orgId, null, "AgentNumbersChanged",
            $"Transfer={agent.TransferNumber ?? "none"}, Phone={agent.PhoneNumber ?? "none"} (platform console)");

        if (string.IsNullOrWhiteSpace(agent.AgentId))
            return Ok(ApiResponse<object>.Ok(new
            {
                transferNumber = agent.TransferNumber,
                phoneNumber = agent.PhoneNumber,
                synced = false,
            }, "Numbers saved. They take effect when the organization is connected."));

        var result = await _liveKit.SyncAgentAsync(orgId);
        if (!result.Success)
            return Ok(ApiResponse<object>.Ok(new
            {
                transferNumber = agent.TransferNumber,
                phoneNumber = agent.PhoneNumber,
                synced = false,
                phoneWarning = result.Error,
            }, $"Numbers saved, but the agent could not be re-synced: {result.Error} Use Re-sync to retry."));

        return Ok(ApiResponse<object>.Ok(new
        {
            transferNumber = agent.TransferNumber,
            phoneNumber = agent.PhoneNumber,
            // A number that could not be routed will not ring the agent, so this has not taken effect.
            synced = result.PhoneWarning is null,
            phoneWarning = result.PhoneWarning,
        }, result.PhoneWarning is null
            ? "Numbers saved and live on the agent."
            : $"Numbers saved. {result.PhoneWarning}"));
    }

    /// <summary>Stops this tenant's agent answering: the number stays on LiveKit, and a call to it is
    /// told it is not in service. Connecting again brings it straight back. Only this organization's
    /// row is touched.</summary>
    [HttpPost("livekit/{orgId:int}/disconnect")]
    public async Task<IActionResult> DisconnectAgent(int orgId)
    {
        var agent = await _settings.GetAgentConfigAsync(orgId);
        if (agent is null)
            return NotFound(ApiResponse<object>.Fail("No agent configuration found for this organization."));

        agent.AgentId = null;
        agent.LastSyncedAt = null;
        await _settings.UpsertAgentConfigAsync(agent);

        await _audit.LogAsync(orgId, null, "AgentDisconnected", "platform console");
        _logger.LogInformation("Agent disconnected for organization {OrgId}.", orgId);

        return Ok(ApiResponse<object>.Ok(new { }, "Agent disconnected."));
    }

    private static string? Mask(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : key.Length <= 4 ? "****" : $"****{key[^4..]}";
}
