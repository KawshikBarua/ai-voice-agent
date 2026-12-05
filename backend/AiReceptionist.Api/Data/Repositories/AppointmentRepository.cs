using AiReceptionist.Api.Common;
using AiReceptionist.Api.Domain;
using Dapper;
using System.Data;

namespace AiReceptionist.Api.Data.Repositories;

/// <summary>
/// Who may take one slot, worked out from the roster (see <see cref="StaffRoster"/>) just before
/// the write. The repository still decides which of them actually gets it, because only the
/// database can tell who is free without racing a second call booking the same minute.
///
/// <c>OnDutyIds</c> is everyone working that slot, and is what capacity is measured against.
/// <c>CandidateIds</c> is who this particular booking may go to, in order of preference: the whole
/// on-duty set when the AI is free to choose, a single id when one person was asked for, and the
/// current holder first when an appointment is being moved.
/// </summary>
public sealed record SlotAssignment(IReadOnlyList<int> OnDutyIds, IReadOnlyList<int> CandidateIds)
{
    public static SlotAssignment Any(IEnumerable<int> onDutyIds)
    {
        var ids = onDutyIds.ToList();
        return new SlotAssignment(ids, ids);
    }

    /// <summary>The same slot, but this booking must go to one named person — who is still only
    /// bookable if they are on duty and free.</summary>
    public SlotAssignment Only(int employeeId) => this with { CandidateIds = [employeeId] };

    /// <summary>Keep whoever holds the appointment if they are free at the new time, otherwise let
    /// it go to anyone else who is. Moving a booking should not move the person unnecessarily.</summary>
    public SlotAssignment Preferring(int? employeeId) =>
        employeeId is { } id && OnDutyIds.Contains(id)
            ? this with { CandidateIds = [id, .. CandidateIds.Where(c => c != id)] }
            : this;
}

public interface IAppointmentRepository
{
    Task<PagedResult<Appointment>> ListAsync(int orgId, DateTime? from, DateTime? to, string? status, int page, int pageSize);
    Task<Appointment?> GetAsync(int orgId, int id);
    /// <summary>Atomically checks capacity/conflicts and inserts. Returns the new id, or null if
    /// the slot is taken. Given an <paramref name="assignment"/>, the employee who gets it is
    /// picked in the same transaction and written back to <see cref="Appointment.EmployeeId"/> on
    /// the argument, so the caller can name them to the person on the phone.</summary>
    Task<int?> TryCreateAsync(Appointment appt, SlotAssignment? assignment = null);
    /// <summary>Atomically checks capacity/conflicts and moves the appointment. Returns false if the new slot is taken.</summary>
    Task<bool> TryRescheduleAsync(int orgId, int id, DateTime startAt, DateTime endAt, SlotAssignment? assignment = null);
    /// <summary>True only when the customer, and the service and staff user when given, all belong
    /// to this organization. Ids posted by a client must pass this before they are stored.</summary>
    Task<bool> ReferencesBelongToOrgAsync(int orgId, int customerId, int? serviceId, int? staffUserId);
    Task UpdateStatusAsync(int orgId, int id, string status);
    Task UpdatePaymentStatusAsync(int orgId, int id, string paymentStatus);
    Task<SidebarCounts> GetSidebarCountsAsync(int orgId);
}

/// <summary>Live badge counts shown next to the sidebar nav items.</summary>
public class SidebarCounts
{
    public int Appointments { get; set; }
    public int Calls { get; set; }
    public int Customers { get; set; }
}

public class AppointmentRepository : IAppointmentRepository
{
    private readonly IDbConnectionFactory _db;
    private readonly ICache _cache;

    public AppointmentRepository(IDbConnectionFactory db, ICache cache)
    {
        _db = db;
        _cache = cache;
    }

    private const string SelectSql = @"
        SELECT a.*, c.Name AS CustomerName, c.Phone AS CustomerPhone, s.Name AS ServiceName,
               u.FullName AS StaffName, e.Name AS EmployeeName
        FROM Appointments a
        JOIN Customers c ON c.Id = a.CustomerId AND c.OrganizationId = a.OrganizationId
        LEFT JOIN Services s ON s.Id = a.ServiceId AND s.OrganizationId = a.OrganizationId
        LEFT JOIN Users u ON u.Id = a.StaffUserId AND u.OrganizationId = a.OrganizationId
        LEFT JOIN Employees e ON e.Id = a.EmployeeId AND e.OrganizationId = a.OrganizationId";

    public async Task<PagedResult<Appointment>> ListAsync(int orgId, DateTime? from, DateTime? to, string? status, int page, int pageSize)
    {
        using var conn = _db.Create();
        var where = "a.OrganizationId = @orgId AND a.IsDeleted = false";
        if (from.HasValue) where += " AND a.StartAt >= @from";
        if (to.HasValue) where += " AND a.StartAt < @to";
        if (!string.IsNullOrWhiteSpace(status)) where += " AND a.Status = @status";
        var p = new { orgId, from, to, status, skip = (page - 1) * pageSize, take = pageSize };

        var total = await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM Appointments a WHERE {where}", p);
        var items = await conn.QueryAsync<Appointment>(
            $"{SelectSql} WHERE {where} ORDER BY a.StartAt DESC, a.Id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", p);

        return new PagedResult<Appointment> { Items = items, Page = page, PageSize = pageSize, TotalCount = total };
    }

    public async Task<Appointment?> GetAsync(int orgId, int id)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<Appointment>(
            $"{SelectSql} WHERE a.OrganizationId = @orgId AND a.Id = @id AND a.IsDeleted = false", new { orgId, id });
    }

    // Bookings for one organization are taken one at a time: every write that checks capacity
    // first takes a transaction-scoped advisory lock keyed on the organization, so the check and
    // the insert see the same picture and two concurrent AI calls cannot both take the last free
    // slot. (SQL Server did this with UPDLOCK/HOLDLOCK range locks; PostgreSQL has no predicate
    // locks at READ COMMITTED, and a lock per organization is both simpler and cheaper than
    // SERIALIZABLE retries.) The lock is released when the transaction ends. Other tenants are
    // never blocked, and nothing else in the system takes this lock.
    private const int BookingLockSpace = 0x424F4F4B; // "BOOK" — the two-key advisory lock namespace

    private static Task LockBookingsAsync(IDbConnection conn, int orgId, IDbTransaction tx) =>
        conn.ExecuteAsync("SELECT pg_advisory_xact_lock(@space, @orgId)",
            new { space = BookingLockSpace, orgId }, tx);

    // This is the pre-roster rule, and still the one used by every organization with no employees
    // on file: capacity is a single number for the whole business
    // (Organizations.MaxConcurrentAppointments — how many chairs, rooms or vans there are).
    private const string SlotIsFreeSql = @"
        (SELECT COUNT(*) FROM Appointments
         WHERE OrganizationId = @OrganizationId AND NOT IsDeleted
           AND Status NOT IN ('Cancelled','Missed')
           AND StartAt < @EndAt AND EndAt > @StartAt
           AND (@ExcludeId IS NULL OR Id <> @ExcludeId))
        < (SELECT COALESCE(MaxConcurrentAppointments, 1) FROM Organizations WHERE Id = @OrganizationId)
        AND (@StaffUserId IS NULL OR NOT EXISTS
            (SELECT 1 FROM Appointments
             WHERE OrganizationId = @OrganizationId AND NOT IsDeleted
               AND Status NOT IN ('Cancelled','Missed') AND StaffUserId = @StaffUserId
               AND StartAt < @EndAt AND EndAt > @StartAt
               AND (@ExcludeId IS NULL OR Id <> @ExcludeId)))";

    /// <summary>
    /// The roster rule, used once the organization has employees: CTEs ending in <c>chosen</c>,
    /// which holds the person the booking goes to, or no row when the slot cannot be taken at all.
    /// Run under <see cref="LockBookingsAsync"/>, so the answer still holds when the write lands.
    ///
    /// Two questions are settled here:
    ///
    /// 1. Is anyone free? The people working the slot with nothing booked across it have to
    ///    outnumber the appointments over the slot with nobody named, which each still take up
    ///    one person. Without that, adding a roster to a tenant who already had bookings would
    ///    read two employees as three parallel appointments.
    /// 2. Which of them gets it? The first free candidate in the caller's order of preference:
    ///    array_position over @CandidateIds sorts them the way the caller listed them, so the
    ///    choice breaks the way the caller meant rather than by whatever the index returns first.
    /// </summary>
    private const string ChooseEmployeeCtes = @"
        unassigned AS (
            SELECT COUNT(*) AS n FROM Appointments
            WHERE OrganizationId = @OrganizationId AND NOT IsDeleted
              AND Status NOT IN ('Cancelled','Missed') AND EmployeeId IS NULL
              AND StartAt < @EndAt AND EndAt > @StartAt
              AND (@ExcludeId IS NULL OR Id <> @ExcludeId)
        ),
        free AS (
            SELECT e.Id FROM Employees e
            WHERE e.OrganizationId = @OrganizationId AND NOT e.IsDeleted AND e.IsActive
              AND (e.Id = ANY(@OnDutyIds) OR e.Id = ANY(@CandidateIds))
              AND NOT EXISTS (SELECT 1 FROM Appointments a
                              WHERE a.OrganizationId = @OrganizationId AND NOT a.IsDeleted
                                AND a.Status NOT IN ('Cancelled','Missed') AND a.EmployeeId = e.Id
                                AND a.StartAt < @EndAt AND a.EndAt > @StartAt
                                AND (@ExcludeId IS NULL OR a.Id <> @ExcludeId))
        ),
        chosen AS (
            SELECT f.Id FROM free f
            WHERE f.Id = ANY(@CandidateIds)
              AND (SELECT COUNT(*) FROM free WHERE Id = ANY(@OnDutyIds)) > (SELECT n FROM unassigned)
            ORDER BY array_position(@CandidateIds::int[], f.Id), f.Id
            LIMIT 1
        )";

    public async Task<int?> TryCreateAsync(Appointment a, SlotAssignment? assignment = null)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();
        await LockBookingsAsync(conn, a.OrganizationId, tx);

        int? id;
        if (assignment is null || assignment.OnDutyIds.Count == 0 || assignment.CandidateIds.Count == 0)
        {
            id = await conn.ExecuteScalarAsync<int?>($@"
                INSERT INTO Appointments (OrganizationId, CustomerId, ServiceId, StaffUserId, EmployeeId, StartAt, EndAt, Status, PaymentStatus, Amount, ServiceAddress, AreaStatus, ServiceLocationJson, IsEmergency, Notes)
                SELECT @OrganizationId, @CustomerId, @ServiceId, @StaffUserId, @EmployeeId, @StartAt, @EndAt, @Status, @PaymentStatus, @Amount, @ServiceAddress, @AreaStatus, @ServiceLocationJson, @IsEmergency, @Notes
                WHERE {SlotIsFreeSql}
                RETURNING Id",
                new
                {
                    a.OrganizationId, a.CustomerId, a.ServiceId, a.StaffUserId, a.EmployeeId, a.StartAt, a.EndAt,
                    a.Status, a.PaymentStatus, a.Amount, a.ServiceAddress, a.AreaStatus, a.ServiceLocationJson, a.IsEmergency, a.Notes,
                    ExcludeId = (int?)null,
                }, tx);
        }
        else
        {
            var row = await conn.QuerySingleOrDefaultAsync<InsertedAppointment>($@"
                WITH {ChooseEmployeeCtes}
                INSERT INTO Appointments (OrganizationId, CustomerId, ServiceId, StaffUserId, EmployeeId, StartAt, EndAt, Status, PaymentStatus, Amount, ServiceAddress, AreaStatus, ServiceLocationJson, IsEmergency, Notes)
                SELECT @OrganizationId, @CustomerId, @ServiceId, @StaffUserId, c.Id, @StartAt, @EndAt, @Status, @PaymentStatus, @Amount, @ServiceAddress, @AreaStatus, @ServiceLocationJson, @IsEmergency, @Notes
                FROM chosen c
                RETURNING Id, EmployeeId",
                new
                {
                    a.OrganizationId, a.CustomerId, a.ServiceId, a.StaffUserId, a.StartAt, a.EndAt,
                    a.Status, a.PaymentStatus, a.Amount, a.ServiceAddress, a.AreaStatus, a.ServiceLocationJson, a.IsEmergency, a.Notes,
                    ExcludeId = (int?)null,
                    // Arrays, not whatever list type the caller built: they travel as int[] parameters.
                    OnDutyIds = assignment.OnDutyIds.ToArray(),
                    CandidateIds = assignment.CandidateIds.ToArray(),
                }, tx);

            id = row?.Id;
            // Written back so the caller can tell the person on the phone who they will be seeing.
            if (row is not null) a.EmployeeId = row.EmployeeId;
        }

        tx.Commit();
        return id;
    }

    private sealed class InsertedAppointment
    {
        public int Id { get; set; }
        public int? EmployeeId { get; set; }
    }

    public async Task<bool> TryRescheduleAsync(int orgId, int id, DateTime startAt, DateTime endAt,
        SlotAssignment? assignment = null)
    {
        using var conn = _db.Create();
        conn.Open();
        using var tx = conn.BeginTransaction();
        await LockBookingsAsync(conn, orgId, tx);

        int rows;
        if (assignment is null || assignment.OnDutyIds.Count == 0 || assignment.CandidateIds.Count == 0)
        {
            rows = await conn.ExecuteAsync($@"
                UPDATE Appointments SET StartAt = @StartAt, EndAt = @EndAt, Status = 'Scheduled', ModifiedAt = (now() AT TIME ZONE 'utc')
                WHERE OrganizationId = @OrganizationId AND Id = @ExcludeId AND NOT IsDeleted
                  AND {SlotIsFreeSql}",
                new
                {
                    OrganizationId = orgId, ExcludeId = (int?)id, StartAt = startAt, EndAt = endAt,
                    StaffUserId = (int?)null,
                }, tx);
        }
        else
        {
            // The appointment being moved is excluded from every conflict check (@ExcludeId), so
            // it never blocks itself and can always be nudged within the time it already holds.
            rows = await conn.ExecuteAsync($@"
                WITH {ChooseEmployeeCtes}
                UPDATE Appointments t SET StartAt = @StartAt, EndAt = @EndAt, EmployeeId = c.Id,
                    Status = 'Scheduled', ModifiedAt = (now() AT TIME ZONE 'utc')
                FROM chosen c
                WHERE t.OrganizationId = @OrganizationId AND t.Id = @ExcludeId AND NOT t.IsDeleted",
                new
                {
                    OrganizationId = orgId, ExcludeId = (int?)id, StartAt = startAt, EndAt = endAt,
                    OnDutyIds = assignment.OnDutyIds.ToArray(),
                    CandidateIds = assignment.CandidateIds.ToArray(),
                }, tx);
        }

        tx.Commit();
        return rows > 0;
    }

    public async Task<bool> ReferencesBelongToOrgAsync(int orgId, int customerId, int? serviceId, int? staffUserId)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (SELECT 1 FROM Customers WHERE Id=@customerId AND OrganizationId=@orgId AND IsDeleted = false)
                AND (@serviceId IS NULL OR EXISTS
                    (SELECT 1 FROM Services WHERE Id=@serviceId AND OrganizationId=@orgId AND IsDeleted = false))
                AND (@staffUserId IS NULL OR EXISTS
                    (SELECT 1 FROM Users WHERE Id=@staffUserId AND OrganizationId=@orgId AND IsDeleted = false))",
            new { orgId, customerId, serviceId, staffUserId });
    }

    public async Task UpdatePaymentStatusAsync(int orgId, int id, string paymentStatus)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(@"
            UPDATE Appointments SET PaymentStatus=@paymentStatus, ModifiedAt=(now() AT TIME ZONE 'utc')
            WHERE OrganizationId=@orgId AND Id=@id AND IsDeleted = false",
            new { orgId, id, paymentStatus });
    }

    /// <summary>Badge counts for the sidebar: appointments awaiting confirmation,
    /// missed calls needing follow-up, and total active customers.</summary>
    /// <summary>
    /// Cached briefly. Three COUNT(*)s is not much on its own, but every open tab asks for them
    /// every minute whether anything happened or not — this collapses a whole team's tabs into
    /// one query per window, and a badge twenty seconds behind is still a badge.
    /// </summary>
    public async Task<SidebarCounts> GetSidebarCountsAsync(int orgId) =>
        await _cache.GetOrSetAsync(CacheKeys.SidebarCounts(orgId), CacheTtl.Counters,
            () => LoadSidebarCountsAsync(orgId)) ?? await LoadSidebarCountsAsync(orgId);

    private async Task<SidebarCounts> LoadSidebarCountsAsync(int orgId)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleAsync<SidebarCounts>(@"
            SELECT
              (SELECT COUNT(*) FROM Appointments
               WHERE OrganizationId=@orgId AND IsDeleted = false
                 AND Status = 'Scheduled' AND StartAt >= (now() AT TIME ZONE 'utc')) AS Appointments,
              (SELECT COUNT(*) FROM CallLogs
               WHERE OrganizationId=@orgId AND IsDeleted = false AND Status='Missed') AS Calls,
              (SELECT COUNT(*) FROM Customers
               WHERE OrganizationId=@orgId AND IsDeleted = false) AS Customers",
            new { orgId });
    }

    public async Task UpdateStatusAsync(int orgId, int id, string status)
    {
        using var conn = _db.Create();
        // One statement: the customer's history moves only if the appointment row was actually
        // updated (it exists, belongs to this organization and is not deleted).
        await conn.ExecuteAsync(@"
            WITH changed AS (
                UPDATE Appointments SET Status=@status, ModifiedAt=(now() AT TIME ZONE 'utc')
                WHERE OrganizationId=@orgId AND Id=@id AND NOT IsDeleted
                RETURNING OrganizationId, CustomerId, StartAt
            )
            -- Completed visits feed returning-customer history (SRS §7)
            UPDATE Customers c SET
                LastVisit = a.StartAt,
                FirstVisit = COALESCE(c.FirstVisit, a.StartAt),
                TotalVisits = c.TotalVisits + 1
            FROM changed a
            WHERE @status = 'Completed' AND a.CustomerId = c.Id AND a.OrganizationId = c.OrganizationId;",
            new { orgId, id, status });
    }
}
