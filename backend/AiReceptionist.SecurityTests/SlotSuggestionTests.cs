using System.Text;
using System.Text.Json;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Controllers;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiReceptionist.SecurityTests;

/// <summary>
/// When John and James are both busy, the voice agent is handed the nearest free times to offer
/// instead of a bare refusal, and nothing is written until the caller picks one.
/// </summary>
internal static class SlotSuggestionTests
{
    private const string AgentKey = "test-agent-key-0123456789-0123456789";
    private const string CallerNumber = "+61400111222";
    private const string Aside = "playful aside";

    // Far enough ahead that "now" never cuts into it. No business hours are set, so 09:00–17:00
    // applies every day, and the organization is on UTC, so local and stored times are the same.
    private static readonly DateTime Day = DateTime.UtcNow.Date.AddDays(10);
    private static readonly string D = Day.ToString("yyyy-MM-dd");

    public static async Task RunAsync()
    {
        var bothTillOne = new[] { Job(1, 1, "12:00", 60), Job(2, 2, "12:00", 60) };
        var oneHour = new { date = D, service = "Repair", time = "12:30" };

        var (taken, _) = await CallAsync("check", bothTillOne, oneHour);
        Check.That(Result(taken).Contains("not available") && Slots(taken) is ["13:00", "13:30"],
            "12:30 with John and James both busy until 13:00 offers 13:00 and 13:30");

        var (finishing, _) = await CallAsync("check", [Job(1, 1, "12:00", 45), Job(2, 2, "12:00", 90)], oneHour);
        Check.That(Slots(finishing).FirstOrDefault() == "12:45",
            "the first offer is the minute somebody finishes, not the next half hour");

        var (offGrid, _) = await CallAsync("check", [Job(1, 1, "09:00", 480)],
            new { date = D, service = "Repair", time = "12:15" });
        Check.That(Result(offGrid).Contains("is free"), "a time off the half hour is checked as asked, not reported taken");

        var (fullDay, _) = await CallAsync("check", [Job(1, 1, "09:00", 480), Job(2, 2, "09:00", 480)],
            new { date = D, service = "Repair" });
        Check.That(Str(fullDay, "date") == Day.AddDays(1).ToString("yyyy-MM-dd") && Slots(fullDay) is ["09:00", "09:30"],
            "a fully booked day offers the first times on the next day");

        var booking = new
        {
            name = "Sam Lee", use_caller_number = "true", service = "Repair", date = D, start_time = "12:30",
            service_address = "1 Test Street",
        };
        var (refused, refusedRepo) = await CallAsync("book", bothTillOne, booking);
        Check.That(Result(refused).Contains("not available") && Slots(refused) is ["13:00", "13:30"],
            "a booking the database refuses comes back with the nearest free times");
        Check.That(refusedRepo.Calls.Count(c => c.Method == "TryCreateAsync") == 1,
            "offering other times does not book one of them");

        var (evening, eveningRepo) = await CallAsync("book", bothTillOne, booking with { start_time = "18:00" });
        Check.That(Slots(evening) is ["15:30", "16:00"] && eveningRepo.Calls.All(c => c.Method != "TryCreateAsync"),
            "a booking after closing offers times inside opening hours and writes nothing");

        var (moved, movedRepo) = await CallAsync("move", bothTillOne, new
        {
            name = "Sam Lee", use_caller_number = "true", new_date = D, new_time = "20:00",
        });
        Check.That(Slots(moved) is ["15:30", "16:00"] && Result(moved).Contains("new_date") &&
                   movedRepo.Calls.All(c => c.Method != "TryRescheduleAsync"),
            "moving an appointment after closing is refused with times inside opening hours");

        var playful = 0;
        for (var i = 0; i < 60; i++)
            if (Result((await CallAsync("check", bothTillOne, oneHour)).Body).Contains(Aside)) playful++;
        Check.That(playful is > 0 and < 60, "the light-hearted remark is suggested sometimes, not every time");

        var urgentPlayful = 0;
        for (var i = 0; i < 30; i++)
            if (Result((await CallAsync("check", bothTillOne, oneHour, urgent: true)).Body).Contains(Aside)) urgentPlayful++;
        Check.That(urgentPlayful == 0, "an urgent job never gets the light-hearted remark");
    }

    private static Appointment Job(int id, int employeeId, string start, int minutes)
    {
        var at = Day + TimeSpan.Parse(start);
        return new Appointment { Id = id, EmployeeId = employeeId, StartAt = at, EndAt = at.AddMinutes(minutes) };
    }

    private static async Task<(JsonElement Body, Fake Appointments)> CallAsync(string tool, Appointment[] taken,
        object args, bool urgent = false)
    {
        var (settings, settingsFake) = Fake.Of<ISettingsRepository>();
        settingsFake.Answers["GetOrganizationAsync"] = _ =>
            Task.FromResult<Organization?>(new Organization { Id = 7, Name = "Test", Timezone = "UTC" });
        var (entitlement, entitlementFake) = Fake.Of<ICallEntitlementService>();
        entitlementFake.Answers["EvaluateAsync"] = _ => Task.FromResult(CallEntitlement.Allowed);

        var (ai, aiFake) = Fake.Of<IAiToolsRepository>();
        aiFake.Answers["FindServiceByNameAsync"] = _ => Task.FromResult<Service?>(
            new Service { Id = 1, Name = "Repair", DurationMinutes = 60, IsEmergency = urgent });
        aiFake.Answers["AppointmentsBetweenAsync"] = a => Task.FromResult<IEnumerable<Appointment>>(
            taken.Where(t => t.StartAt < (DateTime)a[2]! && t.EndAt > (DateTime)a[1]!).ToList());
        aiFake.Answers["UpcomingAppointmentsAsync"] = _ => Task.FromResult<IEnumerable<Appointment>>(
            [new Appointment { Id = 9, CustomerId = 5, EmployeeId = 1, StartAt = Day.AddHours(10), EndAt = Day.AddHours(11) }]);

        var (employees, employeesFake) = Fake.Of<IEmployeeRepository>();
        employeesFake.Answers["LoadRosterAsync"] = _ => Task.FromResult(new StaffRoster(
        [
            new Employee { Id = 1, Name = "John", IsActive = true },
            new Employee { Id = 2, Name = "James", IsActive = true },
        ], []));

        var (customers, customersFake) = Fake.Of<ICustomerRepository>();
        customersFake.Answers["ListByPhoneAsync"] = _ => Task.FromResult(new List<Customer>
        {
            new() { Id = 5, Name = "Sam Lee", Phone = CallerNumber },
        });

        var (area, areaFake) = Fake.Of<IServiceAreaService>();
        areaFake.Answers["EvaluateAsync"] = _ => Task.FromResult(
            new ServiceAreaResult(ServiceAreaStatus.NotConfigured, "", null, null, null, []));

        var (appointments, appointmentsFake) = Fake.Of<IAppointmentRepository>();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [VoiceAgentKeyAttribute.ConfigKey] = AgentKey,
            ["VoiceAgent:RequireCallerId"] = "true",
        }).Build();

        var controller = new AiToolsController(ai, customers, appointments, employees,
            Fake.Of<INotificationService>().Instance, settings, Fake.Of<IHolidayRepository>().Instance,
            entitlement, area, Fake.Of<IKnowledgeLookupService>().Instance,
            config, NullLogger<AiToolsController>.Instance);

        var json = JsonSerializer.Serialize(new { args, call = new { from_number = CallerNumber } });
        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        http.Request.Headers[VoiceAgentKeyAttribute.HeaderName] = AgentKey;
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        var result = tool switch
        {
            "check" => await controller.CheckAvailability(7),
            "book" => await controller.BookAppointment(7),
            _ => await controller.RescheduleAppointment(7),
        };
        var body = JsonSerializer.SerializeToElement(((ObjectResult)result).Value);
        return (body, appointmentsFake);
    }

    private static string Result(JsonElement body) => Str(body, "result") ?? "";

    private static string? Str(JsonElement body, string name) =>
        body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string[] Slots(JsonElement body) =>
        body.TryGetProperty("slots", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(s => s.GetString() ?? "").ToArray()
            : [];
}
