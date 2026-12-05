using System.Reflection;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Controllers;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.SecurityTests;

internal static class AppointmentTests
{
    public static async Task RunAsync()
    {
        var (refused, refusedRepo) = await CreateAsync(referencesAreOwn: false);
        Check.That(refused is NotFoundObjectResult, "booking with another tenant's ids is refused");
        Check.That(refusedRepo.Calls.All(c => c.Method != "TryCreateAsync"), "refused booking is never written");
        var asked = refusedRepo.Calls.Single(c => c.Method == "ReferencesBelongToOrgAsync").Args;
        Check.That((int)asked[0]! == 7, "ownership is checked against the caller's organization, not the posted one");

        var (accepted, acceptedRepo) = await CreateAsync(referencesAreOwn: true);
        Check.That(accepted is OkObjectResult, "booking with own ids still works");
        var written = (Appointment)acceptedRepo.Calls.Single(c => c.Method == "TryCreateAsync").Args[0]!;
        Check.That(written is { Status: "Scheduled", PaymentStatus: "Unpaid", OrganizationId: 7 },
            "client cannot create a booking already paid or completed");

        var sql = (string)typeof(AppointmentRepository)
            .GetField("SelectSql", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
        foreach (var alias in new[] { "c", "s", "u", "e" })
            Check.That(sql.Contains($"{alias}.OrganizationId = a.OrganizationId"),
                $"appointment read join '{alias}' is scoped to the tenant");

        Check.That(Paging.Page(0) == 1 && Paging.Page(-5) == 1 && Paging.Page(int.MaxValue) == 100_000,
            "page numbers are clamped");
        Check.That(SqlUtil.EscapeLike(@"%_\") == @"\%\_\\", "LIKE wildcards (and the escape character itself) are escaped");
    }

    private static async Task<(IActionResult Result, Fake Appointments)> CreateAsync(bool referencesAreOwn)
    {
        var (appointments, appointmentsFake) = Fake.Of<IAppointmentRepository>();
        appointmentsFake.Answers["ReferencesBelongToOrgAsync"] = _ => Task.FromResult(referencesAreOwn);
        appointmentsFake.Answers["TryCreateAsync"] = _ => Task.FromResult<int?>(1);
        var (employees, employeesFake) = Fake.Of<IEmployeeRepository>();
        employeesFake.Answers["LoadRosterAsync"] = _ => Task.FromResult(new StaffRoster([], []));
        var (tenant, tenantFake) = Fake.Of<ITenantProvider>();
        tenantFake.Answers["get_OrganizationId"] = _ => 7;

        var controller = new AppointmentsController(appointments, Fake.Of<ICustomerRepository>().Instance,
            employees, Fake.Of<ISettingsRepository>().Instance, tenant, Fake.Of<IAuditRepository>().Instance);

        var result = await controller.Create(new Appointment
        {
            OrganizationId = 99,
            CustomerId = 1234,
            StartAt = DateTime.UtcNow.AddDays(1),
            EndAt = DateTime.UtcNow.AddDays(1).AddHours(1),
            Status = "Completed",
            PaymentStatus = "Paid",
        });
        return (result, appointmentsFake);
    }
}
