using AiReceptionist.Api.Common;
using AiReceptionist.Api.Domain;
using Dapper;

namespace AiReceptionist.Api.Data.Repositories;

// ---------- Calls ----------

public interface ICallRepository
{
    /// <summary>A page of calls, newest first, narrowed by <paramref name="filter"/>: its range
    /// applies to when the call started, its search to the caller's number and the linked
    /// customer's name, phone and email.</summary>
    Task<CursorPage<CallLog>> ListAsync(int orgId, ListFilter filter, KeysetCursor? after, int pageSize);
    Task<CallLog?> GetAsync(int orgId, int id);

    /// <summary>Records a call. Returns 0 when this call is already on record — the existence check
    /// callers make first is a read, so two reports of the same call can both pass it; the unique
    /// index is what actually decides, and losing that race is not an error.</summary>
    Task<int> CreateAsync(CallLog call);
    Task<bool> ExistsByCallIdAsync(int orgId, string externalCallId);

    /// <summary>
    /// Brings a call already on record into line with a later report of it, and says what its duration
    /// was before and after. Null when the call is not on record.
    ///
    /// The duration is only ever replaced by a real, non-zero length that is longer than the one on
    /// record, and never on a call whose minutes have already been claimed by a closed billing period.
    /// Longer, because the two reports measure the same call from slightly different moments — the
    /// agent from when it joined, LiveKit from when the caller did — and whichever happened to arrive
    /// second used to win, so a call's length (and the bill) depended on network timing. Keeping the
    /// longer makes it the caller's whole time on the line, whichever order they come in. Closed
    /// periods, because an invoice that has gone out stays exactly
    /// as it was issued. Such a call is reported through <see cref="CallCorrection.LockedByInvoice"/> so
    /// the difference can be seen and credited by hand rather than silently re-billed.
    ///
    /// A reading of a call still in progress never changes its status. Any other reading ends a call
    /// that was in progress: with the status it gives, or as Completed when it gives none.
    /// </summary>
    Task<CallCorrection?> ReconcileAsync(int orgId, CallReading fresh);

    /// <summary>Links a call to a customer, unless it is linked already. True when it was linked.</summary>
    Task<bool> LinkCustomerAsync(int orgId, int callLogId, int customerId);

    /// <summary>Calls still marked in progress that nothing has reported on for
    /// <paramref name="quietFor"/>, longest-quiet first.</summary>
    Task<IReadOnlyList<QuietCall>> ListQuietCallsAsync(TimeSpan quietFor, int max);
}

/// <summary>What a <see cref="ICallRepository.ReconcileAsync"/> did to a call, and the call as it now
/// stands. The columns come back in this order, which is how Dapper finds the constructor.</summary>
public sealed record CallCorrection(int CallLogId, int PreviousSeconds, int CurrentSeconds, DateTime? BilledPeriodEnd,
    string PreviousStatus, string CurrentStatus, int? CustomerId, string FromNumber, string? Summary)
{
    public bool DurationChanged => PreviousSeconds != CurrentSeconds;

    /// <summary>The call's minutes were already on a closed period, so its duration was kept.</summary>
    public bool LockedByInvoice => BilledPeriodEnd is not null;

    /// <summary>This reading is the one that ended the call: it was in progress before, and is not now.
    /// Exactly one reading of a call can see this, because the row is locked from read to write.</summary>
    public bool Ended => PreviousStatus == CallStatus.InProgress && CurrentStatus != CallStatus.InProgress;
}

/// <summary>A call still marked in progress that has stopped reporting.</summary>
public sealed record QuietCall(int OrganizationId, string ExternalCallId, int DurationSeconds, DateTime LastReportedAt);

public class CallRepository : ICallRepository
{
    private readonly IDbConnectionFactory _db;
    public CallRepository(IDbConnectionFactory db) => _db = db;

    // Keyset paging on (StartedAt DESC, Id DESC) — see CustomerRepository.ListAsync for why.
    //
    // The row here is the summary only. Transcript, Summary and RecordingUrl are left out: a page
    // of fifty full transcripts is megabytes nobody reads, and GetAsync supplies them for the one
    // call that is opened. What is left is answered entirely from IX_CallLogs_Org_Started, and
    // a date range is a narrower seek on the same index.
    //
    // A search matches the caller's number and the linked customer's name, phone and email as
    // text, and — when it reads as part of a phone number — both numbers digit for digit, so
    // "(555) 010" finds a call from "+15550100151".
    public async Task<CursorPage<CallLog>> ListAsync(int orgId, ListFilter f, KeysetCursor? after, int pageSize)
    {
        var where = "cl.OrganizationId = @orgId AND cl.IsDeleted = false";
        if (f.FromUtc is not null) where += " AND cl.StartedAt >= @from";
        if (f.BeforeUtc is not null) where += " AND cl.StartedAt < @before";
        if (f.Pattern is not null)
        {
            var text = "cl.FromNumber ILIKE @s OR c.Name ILIKE @s OR c.Phone ILIKE @s OR c.Email ILIKE @s";
            where += f.PhoneDigitsPattern is null
                ? $" AND ({text})"
                : $" AND ({text} OR regexp_replace(cl.FromNumber, '[^0-9]', '', 'g') LIKE @digits" +
                  " OR regexp_replace(c.Phone, '[^0-9]', '', 'g') LIKE @digits)";
        }
        // "<= AND (< OR)" rather than "< OR (= AND <)": the leading comparison is one the index
        // can seek on.
        if (after is not null) where += " AND cl.StartedAt <= @at AND (cl.StartedAt < @at OR cl.Id < @id)";

        var p = new DynamicParameters();
        p.Add("s", f.Pattern, System.Data.DbType.String);
        p.Add("digits", f.PhoneDigitsPattern, System.Data.DbType.String);
        p.Add("from", f.FromUtc, System.Data.DbType.DateTime2);
        p.Add("before", f.BeforeUtc, System.Data.DbType.DateTime2);
        p.Add("orgId", orgId);
        // One more than asked for: its presence is what says another page exists.
        p.Add("take", pageSize + 1);
        p.Add("id", after?.Id, System.Data.DbType.Int32);
        p.Add("at", after?.At, System.Data.DbType.DateTime2);

        using var conn = _db.Create();
        var rows = (await conn.QueryAsync<CallLog>($@"
            SELECT cl.Id, cl.OrganizationId, cl.CustomerId, cl.FromNumber, cl.Status,
                   cl.DurationSeconds, cl.StartedAt, c.Name AS CustomerName
            FROM CallLogs cl
            LEFT JOIN Customers c ON c.Id = cl.CustomerId AND c.OrganizationId = cl.OrganizationId
            WHERE {where}
            ORDER BY cl.StartedAt DESC, cl.Id DESC
            LIMIT @take", p)).AsList();

        var items = rows.Take(pageSize).ToList();
        return new CursorPage<CallLog>
        {
            Items = items,
            NextCursor = rows.Count > pageSize ? new KeysetCursor(items[^1].StartedAt, items[^1].Id).ToString() : null,
        };
    }

    public async Task<CallLog?> GetAsync(int orgId, int id)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<CallLog>(@"
            SELECT cl.*, c.Name AS CustomerName FROM CallLogs cl
            LEFT JOIN Customers c ON c.Id = cl.CustomerId AND c.OrganizationId = cl.OrganizationId
            WHERE cl.OrganizationId=@orgId AND cl.Id=@id AND cl.IsDeleted = false", new { orgId, id });
    }

    public async Task<int> CreateAsync(CallLog call)
    {
        using var conn = _db.Create();
        try
        {
            // IsTrial is decided here, from the organization's trial window as it stands when the
            // call is recorded — the one moment that is known to be right (see DbInitializer).
            return await conn.ExecuteScalarAsync<int>(@"
                INSERT INTO CallLogs (OrganizationId, CustomerId, ExternalCallId, FromNumber, Direction, Status, DurationSeconds, Transcript, RecordingUrl, Summary, StartedAt, IsTrial, LastReportedAt)
                SELECT @OrganizationId, @CustomerId, @ExternalCallId, @FromNumber, @Direction, @Status, @DurationSeconds, @Transcript, @RecordingUrl, @Summary, @StartedAt,
                       COALESCE(o.TrialEndsAt > @StartedAt AND COALESCE(o.TrialStartedAt, @StartedAt) <= @StartedAt, false),
                       (now() AT TIME ZONE 'utc')
                FROM Organizations o WHERE o.Id = @OrganizationId
                RETURNING Id", call);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
        {
            // UX_CallLogs_Org_ExternalCallId: another report of the same call got there first. That
            // is the index doing its job, not a fault — the call is on record either way, and the
            // caller must not turn this into a 500 that has it delivered again and again.
            return 0;
        }
    }

    public async Task<bool> ExistsByCallIdAsync(int orgId, string externalCallId)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int>(@"
            SELECT COUNT(*) FROM CallLogs
            WHERE OrganizationId=@orgId AND ExternalCallId=@externalCallId AND IsDeleted = false",
            new { orgId, externalCallId }) > 0;
    }

    public async Task<CallCorrection?> ReconcileAsync(int orgId, CallReading fresh)
    {
        if (fresh.CallId is null) return null;

        using var conn = _db.Create();
        // RETURNING only sees the row as written, so the values being replaced are read by the
        // locking subquery first: FOR UPDATE holds the row from that read to the write, so what is
        // reported as "previous" is exactly what this statement overwrote — and of two readings that
        // arrive together, only one sees the call go from in progress to ended.
        //
        // Status: a reading of a call still in progress (the agent's half-minute report) leaves it as it
        // is, so one that arrives late cannot reopen a call that has ended. Any other reading ends it —
        // as the status it gives, or Completed when it gives none (LiveKit's webhook, a quiet call).
        return await conn.QuerySingleOrDefaultAsync<CallCorrection>(@"
            UPDATE CallLogs c SET
                DurationSeconds = CASE WHEN @seconds IS NOT NULL AND c.BilledPeriodEnd IS NULL
                                            AND @seconds > c.DurationSeconds
                                       THEN @seconds ELSE c.DurationSeconds END,
                Status       = CASE WHEN @inProgress THEN c.Status
                                    WHEN @status IS NOT NULL THEN @status
                                    WHEN c.Status = 'InProgress' THEN 'Completed'
                                    ELSE c.Status END,
                Transcript   = COALESCE(@transcript, c.Transcript),
                RecordingUrl = COALESCE(@recordingUrl, c.RecordingUrl),
                Summary      = COALESCE(@summary, c.Summary),
                LastReportedAt = (now() AT TIME ZONE 'utc')
            FROM (SELECT Id, DurationSeconds, BilledPeriodEnd, Status FROM CallLogs
                  WHERE OrganizationId = @orgId AND ExternalCallId = @callId AND NOT IsDeleted
                  FOR UPDATE) old
            WHERE c.Id = old.Id
            RETURNING c.Id AS CallLogId,
                      old.DurationSeconds AS PreviousSeconds,
                      c.DurationSeconds AS CurrentSeconds,
                      old.BilledPeriodEnd AS BilledPeriodEnd,
                      old.Status AS PreviousStatus,
                      c.Status AS CurrentStatus,
                      c.CustomerId, c.FromNumber, c.Summary",
            new
            {
                orgId,
                callId = fresh.CallId,
                seconds = fresh.DurationSeconds > 0 ? fresh.DurationSeconds : (int?)null,
                inProgress = fresh.InProgress,
                status = fresh.InProgress ? null : fresh.Status,
                transcript = fresh.Transcript,
                recordingUrl = fresh.RecordingUrl,
                summary = fresh.Summary,
            });
    }

    public async Task<bool> LinkCustomerAsync(int orgId, int callLogId, int customerId)
    {
        using var conn = _db.Create();
        return await conn.ExecuteAsync(@"
            UPDATE CallLogs SET CustomerId = @customerId
            WHERE OrganizationId = @orgId AND Id = @callLogId AND CustomerId IS NULL",
            new { orgId, callLogId, customerId }) > 0;
    }

    public async Task<IReadOnlyList<QuietCall>> ListQuietCallsAsync(TimeSpan quietFor, int max)
    {
        using var conn = _db.Create();
        // Read from IX_CallLogs_InProgress, which holds only the calls still in progress. The cut-off is
        // worked out by the database from its own clock, the same one that stamped LastReportedAt.
        return (await conn.QueryAsync<QuietCall>(@"
            SELECT OrganizationId, ExternalCallId, DurationSeconds,
                   COALESCE(LastReportedAt, CreatedAt) AS LastReportedAt
            FROM CallLogs
            WHERE Status = 'InProgress' AND NOT IsDeleted AND ExternalCallId IS NOT NULL
              AND COALESCE(LastReportedAt, CreatedAt) < (now() AT TIME ZONE 'utc') - make_interval(secs => @seconds)
            ORDER BY 4
            LIMIT @max",
            new { seconds = quietFor.TotalSeconds, max })).AsList();
    }
}

// ---------- Knowledge Base ----------

public interface IKnowledgeRepository
{
    Task<IEnumerable<KnowledgeBaseEntry>> ListAsync(int orgId);
    Task<int> CreateAsync(KnowledgeBaseEntry entry);
    Task UpdateAsync(KnowledgeBaseEntry entry);
    Task DeleteAsync(int orgId, int id);
}

public class KnowledgeRepository : IKnowledgeRepository
{
    private readonly IDbConnectionFactory _db;
    public KnowledgeRepository(IDbConnectionFactory db) => _db = db;

    public async Task<IEnumerable<KnowledgeBaseEntry>> ListAsync(int orgId)
    {
        using var conn = _db.Create();
        return await conn.QueryAsync<KnowledgeBaseEntry>(
            "SELECT * FROM KnowledgeBase WHERE OrganizationId=@orgId AND IsDeleted = false ORDER BY SortOrder, Id", new { orgId });
    }

    public async Task<int> CreateAsync(KnowledgeBaseEntry e)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO KnowledgeBase (OrganizationId, Category, Title, Content, SortOrder)
            VALUES (@OrganizationId, @Category, @Title, @Content, @SortOrder)
            RETURNING Id", e);
    }

    public async Task UpdateAsync(KnowledgeBaseEntry e)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE KnowledgeBase SET Category=@Category, Title=@Title, Content=@Content, SortOrder=@SortOrder, ModifiedAt=(now() AT TIME ZONE 'utc')
            WHERE OrganizationId=@OrganizationId AND Id=@Id AND IsDeleted = false", e);
    }

    public async Task DeleteAsync(int orgId, int id)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync("UPDATE KnowledgeBase SET IsDeleted = true WHERE OrganizationId=@orgId AND Id=@id", new { orgId, id });
    }
}

// ---------- Holidays ----------

public interface IHolidayRepository
{
    Task<IEnumerable<Holiday>> ListAsync(int orgId);
    /// <summary>Closures from <paramref name="fromLocalDate"/> onwards — what the AI needs;
    /// last year's holidays would only waste prompt tokens.</summary>
    Task<IEnumerable<Holiday>> ListUpcomingAsync(int orgId, DateTime fromLocalDate, int take = 40);
    Task<Holiday?> FindAsync(int orgId, DateTime localDate);
    Task<int> UpsertAsync(Holiday holiday);
    Task DeleteAsync(int orgId, int id);
}

public class HolidayRepository : IHolidayRepository
{
    private readonly IDbConnectionFactory _db;
    public HolidayRepository(IDbConnectionFactory db) => _db = db;

    public async Task<IEnumerable<Holiday>> ListAsync(int orgId)
    {
        using var conn = _db.Create();
        return await conn.QueryAsync<Holiday>(
            "SELECT * FROM Holidays WHERE OrganizationId=@orgId AND IsDeleted = false ORDER BY Date", new { orgId });
    }

    public async Task<IEnumerable<Holiday>> ListUpcomingAsync(int orgId, DateTime fromLocalDate, int take = 40)
    {
        using var conn = _db.Create();
        return await conn.QueryAsync<Holiday>(@"
            SELECT * FROM Holidays
            WHERE OrganizationId=@orgId AND IsDeleted = false AND Date >= @from
            ORDER BY Date
            LIMIT @take", new { orgId, from = fromLocalDate.Date, take });
    }

    public async Task<Holiday?> FindAsync(int orgId, DateTime localDate)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<Holiday>(
            "SELECT * FROM Holidays WHERE OrganizationId=@orgId AND Date=@date AND IsDeleted = false",
            new { orgId, date = localDate.Date });
    }

    /// <summary>Adding a date that is already marked renames it rather than failing. A settings
    /// screen that 500s on a double-submit would be worse than silently agreeing.</summary>
    public async Task<int> UpsertAsync(Holiday h)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Holidays (OrganizationId, Date, Name)
            VALUES (@OrganizationId, @Date, @Name)
            ON CONFLICT (OrganizationId, Date) WHERE NOT IsDeleted
            DO UPDATE SET Name = EXCLUDED.Name
            RETURNING Id;",
            new { h.OrganizationId, Date = h.Date.Date, h.Name });
    }

    public async Task DeleteAsync(int orgId, int id)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync("UPDATE Holidays SET IsDeleted = true WHERE OrganizationId=@orgId AND Id=@id",
            new { orgId, id });
    }
}

// ---------- Organization / Agent settings ----------

public interface ISettingsRepository
{
    Task<Organization?> GetOrganizationAsync(int orgId);

    /// <summary>The same row straight from the database. For decisions that must not act on a
    /// copy up to <see cref="CacheTtl.Config"/> old — whether a call may be answered — because
    /// suspensions, stopped agents and trials are also written by the console, which cannot clear
    /// this API's cache.</summary>
    Task<Organization?> GetOrganizationFreshAsync(int orgId);

    Task UpdateOrganizationAsync(Organization org);
    Task<AgentConfig?> GetAgentConfigAsync(int orgId);
    Task<int?> FindOrganizationByPhoneNumberAsync(string phoneNumber, int excludeOrgId);

    /// <summary>Takes this number off any hidden organization still holding it. Nobody can reach a
    /// hidden organization, so its number is free, but the unique index cannot see that.</summary>
    Task ReleasePhoneNumberFromHiddenOrganizationsAsync(string phoneNumber);
    Task UpsertAgentConfigAsync(AgentConfig config);
    Task<IEnumerable<int>> GetConnectedOrganizationIdsAsync();
}

public class SettingsRepository : ISettingsRepository
{
    private readonly IDbConnectionFactory _db;
    private readonly ICache _cache;

    public SettingsRepository(IDbConnectionFactory db, ICache cache)
    {
        _db = db;
        _cache = cache;
    }

    /// <summary>
    /// Cached: this row is read on every live-call tool, every prompt build and every dashboard
    /// load, and written only from the two methods below — which drop the key.
    ///
    /// Suspension is deliberately not read through here (see <c>AuthRepository</c>, which asks for
    /// <c>IsActive</c> directly), so an operator switching an account off in the console still
    /// takes effect on the next request rather than at the end of this entry's life.
    /// </summary>
    public Task<Organization?> GetOrganizationAsync(int orgId) =>
        _cache.GetOrSetAsync(CacheKeys.Org(orgId), CacheTtl.Config, () => GetOrganizationFreshAsync(orgId));

    public async Task<Organization?> GetOrganizationFreshAsync(int orgId)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<Organization>(
            "SELECT * FROM Organizations WHERE Id=@orgId AND IsDeleted = false", new { orgId });
    }

    public async Task UpdateOrganizationAsync(Organization org)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE Organizations SET Name=@Name, Industry=@Industry, Logo=@Logo, Address=@Address, Phone=@Phone,
                Email=@Email, Currency=@Currency, TaxRate=@TaxRate, Timezone=@Timezone,
                BusinessHoursJson=@BusinessHoursJson, MaxConcurrentAppointments=@MaxConcurrentAppointments,
                ProductsEnabled=@ProductsEnabled, OnboardingCompleted=@OnboardingCompleted
            WHERE Id=@Id AND IsDeleted = false", org);

        // Business hours and timezone are read by the booking tools mid-call, so this one cannot
        // be left to expire: the agent would keep quoting the old opening times.
        await _cache.RemoveAsync(CacheKeys.Org(org.Id));
    }

    /// <summary>Cached: read by every call as it starts, and by the webhook as it ends.</summary>
    public Task<AgentConfig?> GetAgentConfigAsync(int orgId) =>
        _cache.GetOrSetAsync(CacheKeys.Agent(orgId), CacheTtl.Config, async () =>
        {
            using var conn = _db.Create();
            return await conn.QuerySingleOrDefaultAsync<AgentConfig>(
                "SELECT * FROM AgentConfig WHERE OrganizationId=@orgId", new { orgId });
        });

    // Hidden (soft-deleted) organizations are excluded: they are not taking calls.
    public async Task<IEnumerable<int>> GetConnectedOrganizationIdsAsync()
    {
        using var conn = _db.Create();
        return await conn.QueryAsync<int>(@"
            SELECT ac.OrganizationId
            FROM AgentConfig ac
            JOIN Organizations o ON o.Id = ac.OrganizationId
            WHERE ac.AgentId IS NOT NULL AND o.IsDeleted = false");
    }

    /// <summary>Returns the organization that claims this number, if any. One LiveKit project serves
    /// every tenant and the number dialled is what says whose call it is, so a number may only answer
    /// for one of them — otherwise a tenant could point someone else's number at their own agent.
    /// Compares canonical E.164 values (the form every number is stored in).</summary>
    public async Task<int?> FindOrganizationByPhoneNumberAsync(string phoneNumber, int excludeOrgId)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int?>(@"
            SELECT ac.OrganizationId
            FROM AgentConfig ac
            JOIN Organizations o ON o.Id = ac.OrganizationId
            WHERE ac.PhoneNumber = @phoneNumber
              AND ac.OrganizationId <> @excludeOrgId
              AND o.IsDeleted = false
            LIMIT 1",
            new { phoneNumber, excludeOrgId });
    }

    public async Task ReleasePhoneNumberFromHiddenOrganizationsAsync(string phoneNumber)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE AgentConfig ac SET PhoneNumber = NULL
            FROM Organizations o
            WHERE o.Id = ac.OrganizationId AND ac.PhoneNumber = @phoneNumber AND o.IsDeleted", new { phoneNumber });
    }

    public async Task UpsertAgentConfigAsync(AgentConfig c)
    {
        using var conn = _db.Create();

        // Tenants own their greeting. Only when they leave it blank do we fall back to one
        // generated from the organization name, so a business can never end up greeting
        // callers with someone else's name (or with no name at all).
        if (string.IsNullOrWhiteSpace(c.Greeting))
        {
            var orgName = await conn.ExecuteScalarAsync<string?>(
                "SELECT Name FROM Organizations WHERE Id=@OrganizationId AND IsDeleted = false",
                new { c.OrganizationId });
            c.Greeting = GreetingBuilder.For(orgName);
        }
        else
        {
            c.Greeting = c.Greeting.Trim();
        }

        await conn.ExecuteAsync(@"
            INSERT INTO AgentConfig (OrganizationId, Voice, Language, Greeting, TransferNumber,
                AgentId, PhoneNumber, LastSyncedAt, Enabled, EnabledToolsJson)
            VALUES (@OrganizationId, @Voice, @Language, @Greeting, @TransferNumber,
                @AgentId, @PhoneNumber, @LastSyncedAt, @Enabled, @EnabledToolsJson)
            ON CONFLICT (OrganizationId) DO UPDATE
            SET Voice = EXCLUDED.Voice, Language = EXCLUDED.Language, Greeting = EXCLUDED.Greeting,
                TransferNumber = EXCLUDED.TransferNumber, AgentId = EXCLUDED.AgentId,
                PhoneNumber = EXCLUDED.PhoneNumber, LastSyncedAt = EXCLUDED.LastSyncedAt,
                Enabled = EXCLUDED.Enabled, EnabledToolsJson = EXCLUDED.EnabledToolsJson,
                ModifiedAt = (now() AT TIME ZONE 'utc');", c);

        // Connecting, disconnecting or stopping an agent all land here, and every one of them has
        // to be true for the very next call.
        await _cache.RemoveAsync(CacheKeys.Agent(c.OrganizationId));
    }
}

// ---------- Audit ----------

public interface IAuditRepository
{
    Task LogAsync(int orgId, int? userId, string action, string? details = null, string? ip = null);
}

public class AuditRepository : IAuditRepository
{
    private readonly IDbConnectionFactory _db;
    public AuditRepository(IDbConnectionFactory db) => _db = db;

    public async Task LogAsync(int orgId, int? userId, string action, string? details = null, string? ip = null)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            INSERT INTO AuditLogs (OrganizationId, UserId, Action, Details, IpAddress)
            VALUES (@orgId, @userId, @action, @details, @ip)", new { orgId, userId, action, details, ip });
    }
}
