using AiReceptionist.Api.Common;
using AiReceptionist.Api.Data.Repositories;
using AiReceptionist.Api.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.Api.Controllers;

[ApiController]
[Route("api/v1/customers")]
[Authorize]
public class CustomersController : ControllerBase
{
    private readonly ICustomerRepository _customers;
    private readonly ITenantProvider _tenant;
    private readonly IAuditRepository _audit;
    private readonly ISettingsRepository _settings;

    public CustomersController(ICustomerRepository customers, ITenantProvider tenant, IAuditRepository audit,
        ISettingsRepository settings)
    {
        _customers = customers;
        _tenant = tenant;
        _audit = audit;
        _settings = settings;
    }

    /// <summary>
    /// Customers, most recent visit first. <paramref name="search"/> matches name, phone and
    /// email; <paramref name="from"/> and <paramref name="to"/> are days (yyyy-MM-dd, both
    /// included) on the business's own calendar, applied to <paramref name="dateField"/>.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? search, [FromQuery] string? from,
        [FromQuery] string? to, [FromQuery] CustomerDateField dateField = CustomerDateField.LastVisit,
        [FromQuery] string? cursor = null, [FromQuery] int pageSize = 20)
    {
        var org = await _settings.GetOrganizationAsync(_tenant.OrganizationId);
        if (!ListFilter.TryCreate(search, from, to, TenantTime.Resolve(org?.Timezone), out var filter, out var error))
            return BadRequest(ApiResponse<object>.Fail(error!));

        KeysetCursor? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!KeysetCursor.TryParse(cursor, out var parsed))
                return BadRequest(ApiResponse<object>.Fail("Invalid cursor."));
            after = parsed;
        }

        return Ok(ApiResponse<CursorPage<Customer>>.Ok(
            await _customers.ListAsync(_tenant.OrganizationId, filter, dateField, after, Math.Clamp(pageSize, 1, 100))));
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id)
    {
        var customer = await _customers.GetAsync(_tenant.OrganizationId, id);
        return customer is null
            ? NotFound(ApiResponse<object>.Fail("Customer not found."))
            : Ok(ApiResponse<Customer>.Ok(customer));
    }

    [HttpGet("{id:int}/timeline")]
    public async Task<IActionResult> Timeline(int id) =>
        Ok(ApiResponse<IEnumerable<TimelineEvent>>.Ok(
            await _customers.TimelineAsync(_tenant.OrganizationId, id)));

    [HttpPost]
    [Authorize(Roles = Roles.Staff)]
    public async Task<IActionResult> Create(Customer customer)
    {
        customer.OrganizationId = _tenant.OrganizationId;
        var id = await _customers.CreateAsync(customer);
        await _audit.LogAsync(_tenant.OrganizationId, _tenant.UserId, "CustomerCreated", $"CustomerId={id}");
        customer.Id = id;
        return Ok(ApiResponse<Customer>.Ok(customer, "Customer created successfully."));
    }

    [HttpPut("{id:int}")]
    [Authorize(Roles = Roles.Staff)]
    public async Task<IActionResult> Update(int id, Customer customer)
    {
        customer.Id = id;
        customer.OrganizationId = _tenant.OrganizationId;
        await _customers.UpdateAsync(customer);
        await _audit.LogAsync(_tenant.OrganizationId, _tenant.UserId, "CustomerUpdated", $"CustomerId={id}");
        return Ok(ApiResponse<Customer>.Ok(customer, "Customer updated successfully."));
    }

    [HttpDelete("{id:int}")]
    [Authorize(Roles = Roles.Management)]
    public async Task<IActionResult> Delete(int id)
    {
        await _customers.SoftDeleteAsync(_tenant.OrganizationId, id);
        await _audit.LogAsync(_tenant.OrganizationId, _tenant.UserId, "CustomerDeleted", $"CustomerId={id}");
        return Ok(ApiResponse<object>.Ok(new { }, "Customer deleted."));
    }
}
