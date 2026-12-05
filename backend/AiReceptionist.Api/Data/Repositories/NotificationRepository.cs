using AiReceptionist.Api.Domain;
using Dapper;

namespace AiReceptionist.Api.Data.Repositories;

public interface INotificationRepository
{
    // ---- devices ----
    /// <summary>Registers a browser, or refreshes the row when this endpoint is already known.
    /// Subscribing twice from the same browser yields the same endpoint, so this is idempotent —
    /// which matters, because the page re-subscribes on every load.</summary>
    Task<int> UpsertDeviceAsync(PushDevice device, bool? urgentOnly = null);
    Task<IEnumerable<PushDevice>> ListDevicesAsync(int orgId, int? userId = null);
    /// <summary>The devices to notify for one alert. Urgent reaches everyone; a routine booking
    /// skips the devices that asked to be disturbed only when it matters.</summary>
    Task<IEnumerable<PushDevice>> ListTargetsAsync(int orgId, bool urgent);
    Task RemoveDeviceAsync(string endpoint);
    /// <summary>Removal asked for by a signed-in user: only within their own organization.</summary>
    Task RemoveOwnDeviceAsync(int orgId, string endpoint);
    Task RemoveDeviceAsync(int orgId, int id);
    Task MarkDeviceNotifiedAsync(IEnumerable<int> ids);
    Task RecordDeviceFailureAsync(int id);

    // ---- alerts ----
    Task<int> CreateAlertAsync(Alert alert);
    Task<Alert?> GetAlertAsync(int orgId, int id);
    /// <summary>The dashboard's "needs attention" list, and recent history behind it.</summary>
    Task<IEnumerable<Alert>> ListAlertsAsync(int orgId, bool pendingOnly, int take = 50);
    Task<bool> AcknowledgeAsync(int orgId, int id, int? userId);
    /// <summary>Acknowledges everything outstanding — the "I have seen all of this" button.</summary>
    Task<int> AcknowledgeAllAsync(int orgId, int? userId);
    Task MarkAlertNotifiedAsync(int id);
    /// <summary>Urgent alerts nobody has acknowledged that are due another nudge. Oldest first, so
    /// the longest-ignored emergency is chased ahead of a newer one.</summary>
    Task<IEnumerable<Alert>> ListDueForEscalationAsync(TimeSpan interval, int maxAttempts, int take = 50);
}

public class NotificationRepository : INotificationRepository
{
    private readonly IDbConnectionFactory _db;
    public NotificationRepository(IDbConnectionFactory db) => _db = db;

    // A browser that rotates its keys keeps the same endpoint, so the keys are overwritten rather
    // than trusted: a stale P256dh would make every later push undecryptable, and silently so.
    public async Task<int> UpsertDeviceAsync(PushDevice d, bool? urgentOnly = null)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int>(@"
            -- COALESCE on the insert too, not just on the update. A first enrolment carries no
            -- preference to keep (there is no row yet), and the column is NOT NULL, so passing the
            -- NULL straight through failed every attempt to register a device.
            -- The endpoint is unique among live devices; a device removed earlier is left as it is
            -- and the browser enrols as a new one.
            INSERT INTO PushDevices (OrganizationId, UserId, Endpoint, P256dh, Auth, Label, UrgentOnly)
            VALUES (@OrganizationId, @UserId, @Endpoint, @P256dh, @Auth, @Label, COALESCE(@UrgentOnly, false))
            ON CONFLICT (Endpoint) WHERE NOT IsDeleted DO UPDATE SET
                OrganizationId = EXCLUDED.OrganizationId, UserId = EXCLUDED.UserId,
                P256dh = EXCLUDED.P256dh, Auth = EXCLUDED.Auth, Label = EXCLUDED.Label,
                UrgentOnly = COALESCE(@UrgentOnly, PushDevices.UrgentOnly), FailureCount = 0
            RETURNING Id;",
            new
            {
                d.OrganizationId, d.UserId, d.Endpoint, d.P256dh, d.Auth, d.Label,
                // NULL on a refresh (keep what is stored); a real value only when the owner is
                // actually changing the setting. The COALESCEs in the upsert above do the rest.
                UrgentOnly = urgentOnly,
            });
    }

    public async Task<IEnumerable<PushDevice>> ListDevicesAsync(int orgId, int? userId = null)
    {
        using var conn = _db.Create();
        return await conn.QueryAsync<PushDevice>(@"
            SELECT * FROM PushDevices
            WHERE OrganizationId = @orgId AND IsDeleted = false
              AND (@userId IS NULL OR UserId = @userId)
            ORDER BY CreatedAt DESC", new { orgId, userId });
    }

    public async Task<IEnumerable<PushDevice>> ListTargetsAsync(int orgId, bool urgent)
    {
        using var conn = _db.Create();
        return await conn.QueryAsync<PushDevice>(@"
            SELECT * FROM PushDevices
            WHERE OrganizationId = @orgId AND IsDeleted = false
              AND (@urgent OR NOT UrgentOnly)", new { orgId, urgent });
    }

    // Hard delete, not soft: the subscription is gone at the push service, and the unique index
    // covers live rows only — a tombstone would just stop that browser ever subscribing again.
    public async Task RemoveDeviceAsync(string endpoint)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync("DELETE FROM PushDevices WHERE Endpoint = @endpoint", new { endpoint });
    }

    public async Task RemoveOwnDeviceAsync(int orgId, string endpoint)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(
            "DELETE FROM PushDevices WHERE OrganizationId = @orgId AND Endpoint = @endpoint",
            new { orgId, endpoint });
    }

    public async Task RemoveDeviceAsync(int orgId, int id)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync("DELETE FROM PushDevices WHERE OrganizationId = @orgId AND Id = @id",
            new { orgId, id });
    }

    public async Task MarkDeviceNotifiedAsync(IEnumerable<int> ids)
    {
        var list = ids.ToList();
        if (list.Count == 0) return;
        using var conn = _db.Create();
        await conn.ExecuteAsync(
            "UPDATE PushDevices SET LastNotifiedAt = (now() AT TIME ZONE 'utc'), FailureCount = 0 WHERE Id = ANY(@list)",
            new { list });
    }

    public async Task RecordDeviceFailureAsync(int id)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(
            "UPDATE PushDevices SET FailureCount = FailureCount + 1 WHERE Id = @id", new { id });
    }

    public async Task<int> CreateAlertAsync(Alert a)
    {
        using var conn = _db.Create();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Alerts (OrganizationId, Kind, Severity, Title, Body, Url, AppointmentId)
            VALUES (@OrganizationId, @Kind, @Severity, @Title, @Body, @Url, @AppointmentId)
            RETURNING Id", a);
    }

    private const string SelectAlertSql = @"
        SELECT a.*, u.FullName AS AcknowledgedByName
        FROM Alerts a
        LEFT JOIN Users u ON u.Id = a.AcknowledgedByUserId AND u.OrganizationId = a.OrganizationId";

    public async Task<Alert?> GetAlertAsync(int orgId, int id)
    {
        using var conn = _db.Create();
        return await conn.QuerySingleOrDefaultAsync<Alert>(
            $"{SelectAlertSql} WHERE a.OrganizationId = @orgId AND a.Id = @id", new { orgId, id });
    }

    public async Task<IEnumerable<Alert>> ListAlertsAsync(int orgId, bool pendingOnly, int take = 50)
    {
        using var conn = _db.Create();
        var where = pendingOnly ? " AND a.AcknowledgedAt IS NULL" : "";
        return await conn.QueryAsync<Alert>($@"
            {SelectAlertSql}
            WHERE a.OrganizationId = @orgId{where}
            ORDER BY CASE WHEN a.AcknowledgedAt IS NULL THEN 0 ELSE 1 END,
                     CASE WHEN a.Severity = 'Urgent' THEN 0 ELSE 1 END,
                     a.CreatedAt DESC
            OFFSET 0 ROWS FETCH NEXT @take ROWS ONLY", new { orgId, take });
    }

    // Only the first acknowledgement counts, so two people opening the dashboard at the same
    // moment do not overwrite each other's name on it.
    public async Task<bool> AcknowledgeAsync(int orgId, int id, int? userId)
    {
        using var conn = _db.Create();
        var rows = await conn.ExecuteAsync(@"
            UPDATE Alerts SET AcknowledgedAt = (now() AT TIME ZONE 'utc'), AcknowledgedByUserId = @userId
            WHERE OrganizationId = @orgId AND Id = @id AND AcknowledgedAt IS NULL",
            new { orgId, id, userId });
        return rows > 0;
    }

    public async Task<int> AcknowledgeAllAsync(int orgId, int? userId)
    {
        using var conn = _db.Create();
        return await conn.ExecuteAsync(@"
            UPDATE Alerts SET AcknowledgedAt = (now() AT TIME ZONE 'utc'), AcknowledgedByUserId = @userId
            WHERE OrganizationId = @orgId AND AcknowledgedAt IS NULL", new { orgId, userId });
    }

    public async Task MarkAlertNotifiedAsync(int id)
    {
        using var conn = _db.Create();
        await conn.ExecuteAsync(
            "UPDATE Alerts SET NotifiedCount = NotifiedCount + 1, LastNotifiedAt = (now() AT TIME ZONE 'utc') WHERE Id = @id",
            new { id });
    }

    public async Task<IEnumerable<Alert>> ListDueForEscalationAsync(TimeSpan interval, int maxAttempts, int take = 50)
    {
        using var conn = _db.Create();
        // Claimed, not just listed: LastNotifiedAt is moved on in the same statement that picks the
        // alerts, and rows another sweep already holds are skipped (FOR UPDATE SKIP LOCKED). Two API processes on
        // one database — a dev server and a release build, say — would otherwise both re-send the
        // same alert in the same minute, and the phone would show it twice.
        //
        // Measured from CreatedAt until the first delivery has been recorded. An alert is written
        // before it is pushed, and a sweep landing in that gap used to see "never notified" and
        // send it a second time, a second or two after the first.
        return await conn.QueryAsync<Alert>(@"
            WITH due AS (
                SELECT a.Id FROM Alerts a
                WHERE a.AcknowledgedAt IS NULL AND a.Severity = 'Urgent'
                  AND a.NotifiedCount < @maxAttempts
                  AND COALESCE(a.LastNotifiedAt, a.CreatedAt) < (now() AT TIME ZONE 'utc') - make_interval(secs => @seconds)
                  -- Nothing to chase with. Without this the worker would pick the same alert up every
                  -- minute forever for an organization that has never registered a device, delivering
                  -- nothing and saying so in the log each time.
                  AND EXISTS (SELECT 1 FROM PushDevices d
                              WHERE d.OrganizationId = a.OrganizationId AND d.IsDeleted = false)
                ORDER BY a.CreatedAt
                LIMIT @take
                FOR UPDATE OF a SKIP LOCKED)
            UPDATE Alerts a SET LastNotifiedAt = (now() AT TIME ZONE 'utc')
            FROM due
            WHERE a.Id = due.Id
            RETURNING a.*;",
            new { take, maxAttempts, seconds = (int)interval.TotalSeconds });
    }
}
