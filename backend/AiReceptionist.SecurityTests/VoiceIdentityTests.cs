using System.Text;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Controllers;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiReceptionist.SecurityTests;

internal static class VoiceIdentityTests
{
    private const string AgentKey = "test-agent-key-0123456789-0123456789";
    private const string OnFile = "+61400111222";

    public static async Task RunAsync()
    {
        var other = await CancelAsync(callerId: "+61400999888", key: AgentKey);
        Check.That(other.Customers.Calls.All(c => c.Method != "ListByPhoneAsync"),
            "a caller on another number cannot reach the booking by name and phone");

        var withheld = await CancelAsync(callerId: null, key: AgentKey);
        Check.That(withheld.Customers.Calls.All(c => c.Method != "ListByPhoneAsync"),
            "a withheld number cannot either");

        var own = await CancelAsync(callerId: OnFile, key: AgentKey);
        Check.That(own.Customers.Calls.Any(c => c.Method == "ListByPhoneAsync"),
            "a caller on the booking's number gets through to the lookup");

        var noKey = await CancelAsync(callerId: OnFile, key: "wrong");
        Check.That(noKey.Result is UnauthorizedObjectResult && noKey.BodyRead == 0,
            "a tool call without the agent key is refused before its body is read");
    }

    private static async Task<(IActionResult Result, Fake Customers, long BodyRead)> CancelAsync(
        string? callerId, string key)
    {
        var (settings, settingsFake) = Fake.Of<ISettingsRepository>();
        settingsFake.Answers["GetOrganizationAsync"] = _ =>
            Task.FromResult<Organization?>(new Organization { Id = 7, Name = "Test", Timezone = "UTC" });
        var (entitlement, entitlementFake) = Fake.Of<ICallEntitlementService>();
        entitlementFake.Answers["EvaluateAsync"] = _ => Task.FromResult(CallEntitlement.Allowed);
        var (customers, customersFake) = Fake.Of<ICustomerRepository>();
        customersFake.Answers["ListByPhoneAsync"] = _ => Task.FromResult(new List<Customer>());

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [VoiceAgentKeyAttribute.ConfigKey] = AgentKey,
            ["VoiceAgent:RequireCallerId"] = "true",
        }).Build();

        var controller = new AiToolsController(Fake.Of<IAiToolsRepository>().Instance, customers,
            Fake.Of<IAppointmentRepository>().Instance, Fake.Of<IEmployeeRepository>().Instance,
            Fake.Of<INotificationService>().Instance, settings, Fake.Of<IHolidayRepository>().Instance,
            entitlement, Fake.Of<IServiceAreaService>().Instance, Fake.Of<IKnowledgeLookupService>().Instance,
            config, NullLogger<AiToolsController>.Instance);

        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            args = new { name = "Sam Lee", phone = OnFile },
            call = new { from_number = callerId },
        });
        var body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var http = new DefaultHttpContext();
        http.Request.Body = body;
        http.Request.Headers[VoiceAgentKeyAttribute.HeaderName] = key;
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        var result = await controller.CancelAppointment(7);
        return (result, customersFake, body.CanRead ? body.Position : -1);
    }
}
