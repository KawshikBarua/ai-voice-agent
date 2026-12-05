using AiReceptionist.SuperAdmin.Data.Repositories;
using AiReceptionist.SuperAdmin.Data.Repositories.Interface;
using AiReceptionist.SuperAdmin.Models;
using Microsoft.AspNetCore.Mvc;

namespace AiReceptionist.SuperAdmin.Controllers;

/// <summary>Every call to the tenant API with its request and response, for tracing what a customer,
/// the voice agent or a webhook sent and what the API answered.</summary>
public class RequestLogsController : PlatformControllerBase
{
    private const int PageSize = 50;
    private readonly IRequestLogReader _logs;
    private readonly IUserAccountRepository _accounts;

    public RequestLogsController(IRequestLogReader logs, IUserAccountRepository accounts)
    {
        _logs = logs;
        _accounts = accounts;
    }

    public async Task<IActionResult> Index([FromQuery] RequestLogFilter filter)
    {
        var (rows, hasMore) = await _logs.SearchAsync(filter, PageSize);
        return View(new RequestLogListViewModel
        {
            Filter = filter,
            Rows = rows,
            NextBefore = hasMore ? rows[^1].Id : null,
            Organizations = await _accounts.ListOrganizationOptionsAsync(),
        });
    }

    public async Task<IActionResult> Details(long id)
    {
        var entry = await _logs.GetAsync(id);
        return entry is null ? NotFound() : View(entry);
    }
}
