using System.Text.Json;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Services;
using AiReceptionist.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.Api.Controllers;

/// <summary>What the voice agent knows about a call, while it runs (<paramref name="InProgress"/>) or once
/// it has ended. Times are Unix milliseconds; while the call runs, <paramref name="EndedAtMs"/> is the
/// moment of the report. An agent that predates in-progress reports leaves it out, which reads as false.</summary>
public record CallReport(string? CallId, string? FromNumber, bool WebCall, long StartedAtMs, long EndedAtMs,
    bool Transferred, string? Transcript, string? Summary, string? RecordingUrl, bool InProgress = false);

/// <summary>
/// The API side of the LiveKit voice agent (the Node worker in /agent).
///
/// Nothing is pushed to LiveKit ahead of a call. The agent asks for the tenant's whole call — prompt,
/// stages, tools, voice, greeting, and whether it may answer at all — when a call starts, so an edit in
/// the dashboard is live on the very next call and there is no remote copy to drift. Its tools then call
/// back into <see cref="AiToolsController"/>, and it reports the finished call here.
/// </summary>
[ApiController]
[Route("api/v1/voice")]
[AllowAnonymous]
public class VoiceAgentController : ControllerBase
{
    private readonly ISettingsRepository _settings;
    private readonly IPromptBuilderService _prompts;
    private readonly IBusinessLocationRepository _locations;
    private readonly ICallEntitlementService _entitlement;
    private readonly ICallRecorder _recorder;
    private readonly ILiveKitConnectionRepository _connection;
    private readonly IConfiguration _config;
    private readonly ILogger<VoiceAgentController> _logger;

    public VoiceAgentController(ISettingsRepository settings, IPromptBuilderService prompts,
        IBusinessLocationRepository locations, ICallEntitlementService entitlement, ICallRecorder recorder,
        ILiveKitConnectionRepository connection, IConfiguration config, ILogger<VoiceAgentController> logger)
    {
        _settings = settings;
        _prompts = prompts;
        _locations = locations;
        _entitlement = entitlement;
        _recorder = recorder;
        _connection = connection;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Everything the agent needs to answer one call for this organization. Not found for one whose
    /// agent has not been connected from the super admin console, which the agent treats as a number
    /// that is not in service.
    ///
    /// Answers for an organization that is not entitled to calls too, with <c>allowed</c> false: the
    /// agent then says the refusal and hangs up, instead of failing in a way the caller hears as
    /// dead air.
    /// </summary>
    [HttpGet("agent/{orgId:int}/config")]
    [VoiceAgentKey]
    public async Task<IActionResult> GetAgentConfig(int orgId)
    {
        var org = await _settings.GetOrganizationAsync(orgId);
        if (org is null) return NotFound(new { error = "Unknown organization." });

        var agent = await _settings.GetAgentConfigAsync(orgId);
        if (string.IsNullOrWhiteSpace(agent?.AgentId))
            return NotFound(new { error = "This organization's agent is not connected." });

        var entitlement = await _entitlement.EvaluateAsync(orgId);
        if (!entitlement.IsAllowed)
            _logger.LogWarning("Voice agent config for organization {OrgId} says refuse: {Reason}.",
                orgId, entitlement.Explain());

        var prompt = await _prompts.BuildAgentPromptAsync(orgId);
        var hasServiceArea = (await _locations.ListActiveAsync(orgId)).Count > 0;
        var flow = CallFlowBuilder.Build(IndustryTemplates.Resolve(org.Industry), hasServiceArea,
            agent.TransferNumber, prompt);
        var tz = TenantTime.Resolve(org.Timezone);
        var tts = _config["LiveKit:Tts"] ?? "google/gemini-3.8-flash-lite-tts";
        var connection = await _connection.GetEffectiveAsync();

        return Ok(new
        {
            organizationId = org.Id,
            organizationName = org.Name,
            timezone = org.Timezone,
            localTime = $"{TenantTime.Describe(TenantTime.NowLocal(tz))} ({org.Timezone})",
            allowed = entitlement.IsAllowed,
            greeting = string.IsNullOrWhiteSpace(agent.Greeting) ? GreetingBuilder.For(org.Name) : agent.Greeting,
            language = string.IsNullOrWhiteSpace(agent.Language) ? "en-US" : agent.Language,
            models = new
            {
                stt = _config["LiveKit:Stt"] ?? "deepgram/nova-3",
                // Platform-wide, chosen in the super admin console (LiveKit:Llm until one is chosen).
                llm = connection.Llm ?? AgentLanguageModels.DefaultId,
                tts,
                voice = AgentVoices.Find(agent.Voice, connection.DefaultVoiceId).VoiceFor(tts),
            },
            generalPrompt = prompt.General,
            startStage = AgentStates.Triage,
            generalTools = flow.GeneralTools.Select(Tool),
            stages = flow.Stages.Select(s => new
            {
                name = s.Name,
                prompt = s.Prompt,
                tools = s.Tools.Select(Tool),
                edges = s.Edges.Select(e => new { to = e.To, when = e.When }),
            }),
        });

        static object Tool(CallTool tool) => new
        {
            kind = tool.Kind switch
            {
                CallToolKind.Custom => "custom",
                CallToolKind.EndCall => "end_call",
                CallToolKind.TransferCall => "transfer_call",
                _ => throw new InvalidOperationException($"No agent kind for a {tool.Kind} tool."),
            },
            name = tool.Name,
            description = tool.Description,
            parameters = tool.Parameters,
            whileWaiting = tool.WhileWaiting,
            transferTo = tool.TransferTo,
        };
    }

    /// <summary>
    /// The same config, for a phone call: found by the number the caller dialled, which the agent
    /// reads off the call (LiveKit's <c>sip.trunkPhoneNumber</c>). One trunk and one dispatch rule
    /// serve every tenant's number, so the number is the only thing that says whose call it is —
    /// matched against the phone number set for each organization in the super admin console.
    /// </summary>
    [HttpGet("agent/by-number/config")]
    [VoiceAgentKey]
    public async Task<IActionResult> GetAgentConfigByNumber([FromQuery] string? to)
    {
        // As LiveKit reports it: its own numbers come without the '+', so ToE164 alone refused every
        // call to them and the agent, with no config, never said a word.
        var dialed = PhoneUtil.FromNetwork(to);
        if (dialed is null) return BadRequest(new { error = "Give the dialled number in international format." });

        // No organization is excluded: every live organization's number is a candidate.
        var orgId = await _settings.FindOrganizationByPhoneNumberAsync(dialed, excludeOrgId: 0);
        if (orgId is null)
        {
            _logger.LogWarning("A call to {Number} reached the voice agent, but no organization has that number.", dialed);
            return NotFound(new { error = $"No organization answers {dialed}." });
        }

        return await GetAgentConfig(orgId.Value);
    }

    /// <summary>
    /// The agent's reports of a call: as it starts and every half minute while it runs (in progress), and
    /// once it has ended. What history and billed minutes are built from. LiveKit's webhook records the
    /// same call if the final report never arrives (see <see cref="LiveKitWebhookController"/>), and
    /// either can be first; a call that stops reporting is closed by <see cref="Services.QuietCallWorker"/>.
    /// </summary>
    [HttpPost("agent/{orgId:int}/calls")]
    [VoiceAgentKey]
    public async Task<IActionResult> ReportCall(int orgId, CallReport report)
    {
        if (string.IsNullOrWhiteSpace(report.CallId))
            return BadRequest(new { error = "The report names no call." });
        if (await _settings.GetOrganizationAsync(orgId) is null)
            return NotFound(new { error = "Unknown organization." });

        await _recorder.RecordAsync(orgId, new CallReading
        {
            CallId = report.CallId,
            FromNumber = report.WebCall ? "web-call" : PhoneUtil.Normalize(report.FromNumber),
            StartedAtUtc = report.StartedAtMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(report.StartedAtMs).UtcDateTime
                : DateTime.UtcNow,
            DurationSeconds = CallDuration.Resolve(report.StartedAtMs, report.EndedAtMs),
            InProgress = report.InProgress,
            Status = report.InProgress ? CallStatus.InProgress
                : report.Transferred ? CallStatus.Transferred : CallStatus.Completed,
            Transcript = string.IsNullOrWhiteSpace(report.Transcript) ? null : report.Transcript,
            Summary = string.IsNullOrWhiteSpace(report.Summary) ? null : report.Summary,
            RecordingUrl = string.IsNullOrWhiteSpace(report.RecordingUrl) ? null : report.RecordingUrl,
        });

        return Ok(new { recorded = true });
    }

    /// <summary>
    /// A browser test call to this organization's LiveKit agent: a token for a fresh room that has
    /// LiveKit dispatch the agent into it, and a link that joins the room from LiveKit Meet with a
    /// microphone. Platform-only, because the call books and reads real data for the tenant.
    /// </summary>
    [HttpPost("test-session/{orgId:int}")]
    [PlatformKey]
    public async Task<IActionResult> CreateTestSession(int orgId)
    {
        var connection = await _connection.GetEffectiveAsync();
        if (!connection.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse<object>.Fail(
                "LiveKit is not connected. Set the project URL, API key and API secret on the LiveKit screen."));

        if (await _settings.GetOrganizationAsync(orgId) is null)
            return NotFound(ApiResponse<object>.Fail("Organization not found."));

        if (string.IsNullOrWhiteSpace((await _settings.GetAgentConfigAsync(orgId))?.AgentId))
            return BadRequest(ApiResponse<object>.Fail("Connect this organization's agent first."));

        var url = connection.Url!;

        var room = $"test-org{orgId}-{Guid.NewGuid():N}"[..24];
        var token = LiveKitToken.ForRoomWithAgent(connection.ApiKey!, connection.ApiSecret!, room, identity: $"tester-{room}",
            displayName: "Test caller", lifetime: TimeSpan.FromMinutes(30),
            agentName: _config["LiveKit:AgentName"] ?? "frontly-receptionist",
            agentMetadata: JsonSerializer.Serialize(new { orgId }));

        return Ok(ApiResponse<object>.Ok(new
        {
            url,
            room,
            token,
            joinUrl = $"https://meet.livekit.io/custom?liveKitUrl={Uri.EscapeDataString(url)}&token={Uri.EscapeDataString(token)}",
        }, "Test session created. The link is good for 30 minutes."));
    }
}
