using Dapper;
using Microsoft.Data.SqlClient;

namespace AiReceptionist.Api.Data;

/// <summary>Creates the AiDB database, schema and demo seed data on startup (idempotent).</summary>
public static class DbInitializer
{
    public static void Initialize(IConfiguration configuration, ILogger logger)
    {
        var masterCs = configuration.GetConnectionString("Master");
        var aidbCs = configuration.GetConnectionString("AiDB")!;

        // Shared hosts hand out one pre-made database under a name of their choosing and no right
        // to create another, so an empty Master string means "AiDB already exists — use it".
        if (!string.IsNullOrWhiteSpace(masterCs))
        {
            using var master = new SqlConnection(masterCs);
            master.Execute("IF DB_ID('AiDB') IS NULL CREATE DATABASE AiDB;");
        }

        using var db = new SqlConnection(aidbCs);
        db.Execute(Schema);

        // Before anything below reads the columns under their new names. Each statement is its own
        // batch, because SQL Server resolves column names when a batch is compiled.
        foreach (var statement in LiveKitMigrationStatements)
            db.Execute(statement);

        // Not fatal, because the API has to start for an operator to fix it. Neither organization can
        // be picked for them, and until one gives the number up its calls can reach either.
        if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = 'UX_AgentConfig_PhoneNumber'") == 0)
            logger.LogError(
                "Two organizations have the same phone number, so calls to it could reach either: {Numbers}. " +
                "Change one in the super admin console and restart the API.",
                string.Join(", ", db.Query<string>(
                    "SELECT PhoneNumber FROM AgentConfig WHERE PhoneNumber IS NOT NULL GROUP BY PhoneNumber HAVING COUNT(*) > 1")));

        // Billing: subscriptions, tiers, Stripe linkage, closed usage periods and mirrored
        // invoices. Nominally the super admin console's territory, but this API serves the Stripe
        // webhook and the tenant billing page, so it cannot wait for the console to have started.
        // The statements are shared source (see BillingSchema) and idempotent in either order.
        foreach (var statement in Shared.BillingSchema.Statements)
            db.Execute(statement);

        // Runs last because it reaches across both halves of the schema: call rows created above,
        // closed billing periods created by BillingSchema.
        foreach (var statement in CallMeteringStatements)
            db.Execute(statement);

        var orgCount = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Organizations");
        if (orgCount == 0)
        {
            Seed(db, SeedPassword(configuration, "Seed:AdminPassword", "Admin123!"));
            logger.LogInformation("AiDB seeded with demo organization.");
        }

        // One-time cleanup: canonicalize stored phone numbers (idempotent).
        db.Execute("UPDATE Customers SET Phone = REPLACE(REPLACE(REPLACE(REPLACE(Phone,' ',''),'-',''),'(',''),')','') WHERE Phone LIKE '%[ ()-]%'");

        // Seed the single central LiveKit connection from appsettings on first run, so an
        // existing appsettings-based setup migrates into the DB with no manual step.
        var hasConnection = db.ExecuteScalar<int>("SELECT COUNT(*) FROM LiveKitConnection");
        if (hasConnection == 0)
        {
            db.Execute(@"
                INSERT INTO LiveKitConnection (Url, ApiKey, ApiSecret, DefaultVoiceId)
                VALUES (@Url, @ApiKey, @ApiSecret, @DefaultVoiceId);",
                new
                {
                    Url = configuration["LiveKit:Url"],
                    ApiKey = configuration["LiveKit:ApiKey"],
                    ApiSecret = configuration["LiveKit:ApiSecret"],
                    DefaultVoiceId = configuration["LiveKit:DefaultVoiceId"],
                });
            logger.LogInformation("Seeded central LiveKit connection from appsettings.");
        }

        // Ensure a SuperAdmin exists (platform operator).
        var superAdmins = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Users WHERE Role='SuperAdmin' AND IsDeleted=0");
        var firstOrgId = db.ExecuteScalar<int?>("SELECT TOP 1 Id FROM Organizations ORDER BY Id");
        if (superAdmins == 0 && firstOrgId.HasValue)
        {
            var superHash = BCrypt.Net.BCrypt.HashPassword(
                SeedPassword(configuration, "Seed:SuperAdminPassword", "Super123!"));
            db.Execute(@"
                INSERT INTO Users (OrganizationId, FullName, Email, PasswordHash, Role, EmailVerified)
                VALUES (@orgId, 'Platform Admin', 'superadmin@demo.com', @superHash, 'SuperAdmin', 1);",
                new { orgId = firstOrgId.Value, superHash });
            logger.LogInformation("Seeded SuperAdmin user superadmin@demo.com.");
        }

        logger.LogInformation("AiDB is ready.");
    }

    /// <summary>The demo accounts' passwords are in this repository, which is fine on localhost and
    /// an open door on any public URL — the SuperAdmin one can read and replace the LiveKit keys. A
    /// hosted copy sets its own; everywhere else keeps the documented defaults.</summary>
    private static string SeedPassword(IConfiguration configuration, string key, string fallback) =>
        configuration[key] is { Length: > 0 } configured ? configured : fallback;

    private static void Seed(SqlConnection db, string adminPassword)
    {
        var orgId = db.ExecuteScalar<int>(@"
            INSERT INTO Organizations (Name, Industry, Address, Phone, Email, Currency, Timezone, BusinessHoursJson, ProductsEnabled, OnboardingCompleted)
            OUTPUT INSERTED.Id
            VALUES ('Demo Clinic', 'Medical Clinic', '123 Main Street, Springfield', '+1 555 010 0100',
                    'hello@democlinic.com', 'USD', 'America/New_York',
                    '{""mon-fri"":""09:00-17:00"",""sat"":""10:00-14:00"",""sun"":""closed""}', 1, 1);");

        var hash = BCrypt.Net.BCrypt.HashPassword(adminPassword);
        db.Execute(@"
            INSERT INTO Users (OrganizationId, FullName, Email, PasswordHash, Role, EmailVerified)
            VALUES (@orgId, 'Victoria Adams', 'admin@demo.com', @hash, 'OrgAdmin', 1);",
            new { orgId, hash });

        db.Execute(@"
            INSERT INTO Services (OrganizationId, Name, Description, DurationMinutes, MinPrice, MaxPrice, IsEmergency) VALUES
            (@orgId, 'Consultation', 'General consultation with a specialist', 30, 50, 80, 0),
            (@orgId, 'Cardiology Check', 'Full cardiology screening', 40, 120, 180, 0),
            (@orgId, 'Dental Cleaning', 'Routine dental cleaning', 60, 90, 120, 0),
            (@orgId, 'Emergency Visit', 'Same-day urgent visit', 30, 150, 250, 1);",
            new { orgId });

        db.Execute(@"
            INSERT INTO Products (OrganizationId, Name, Sku, Category, Price, Quantity) VALUES
            (@orgId, 'Ibuprofen 200mg', 'MED-001', 'Medication', 8.50, 120),
            (@orgId, 'Vitamin B12', 'MED-002', 'Supplement', 12.00, 80),
            (@orgId, 'Faringosept', 'MED-003', 'Medication', 6.75, 60);",
            new { orgId });

        db.Execute(@"
            INSERT INTO Customers (OrganizationId, Name, Phone, Email, FirstVisit, LastVisit, TotalVisits) VALUES
            (@orgId, 'John Carter', '+1 555 010 0001', 'john.carter@mail.com', DATEADD(month,-6,GETUTCDATE()), DATEADD(day,-10,GETUTCDATE()), 5),
            (@orgId, 'Emma Wilson', '+1 555 010 0002', 'emma.w@mail.com', DATEADD(month,-3,GETUTCDATE()), DATEADD(day,-2,GETUTCDATE()), 3),
            (@orgId, 'Liam Brooks', '+1 555 010 0003', NULL, DATEADD(month,-1,GETUTCDATE()), NULL, 1);",
            new { orgId });

        db.Execute(@"
            DECLARE @c1 INT = (SELECT TOP 1 Id FROM Customers WHERE OrganizationId=@orgId ORDER BY Id);
            DECLARE @c2 INT = (SELECT Id FROM Customers WHERE OrganizationId=@orgId AND Name='Emma Wilson');
            DECLARE @s1 INT = (SELECT TOP 1 Id FROM Services WHERE OrganizationId=@orgId ORDER BY Id);
            DECLARE @s2 INT = (SELECT Id FROM Services WHERE OrganizationId=@orgId AND Name='Cardiology Check');
            DECLARE @staff INT = (SELECT TOP 1 Id FROM Users WHERE OrganizationId=@orgId);

            INSERT INTO Appointments (OrganizationId, CustomerId, ServiceId, StaffUserId, StartAt, EndAt, Status, PaymentStatus, Amount, Notes) VALUES
            (@orgId, @c1, @s2, @staff, DATEADD(hour, 14, CAST(CAST(GETUTCDATE() AS date) AS datetime2)), DATEADD(hour, 15, CAST(CAST(GETUTCDATE() AS date) AS datetime2)), 'Confirmed', 'Paid', 150, 'Cardiologist – Dr. Richard Michels'),
            (@orgId, @c2, @s1, @staff, DATEADD(hour, 11, CAST(CAST(GETUTCDATE() AS date) AS datetime2)), DATEADD(hour, 12, CAST(CAST(GETUTCDATE() AS date) AS datetime2)), 'Scheduled', 'Unpaid', 65, 'Dentist – Dr. Marie Jordan'),
            (@orgId, @c1, @s1, @staff, DATEADD(day, 2, GETUTCDATE()), DATEADD(day, 2, DATEADD(minute, 30, GETUTCDATE())), 'Scheduled', 'Unpaid', 50, NULL);

            INSERT INTO CallLogs (OrganizationId, CustomerId, FromNumber, Status, DurationSeconds, Summary, StartedAt) VALUES
            (@orgId, @c1, '+1 555 010 0001', 'Completed', 245, 'Booked cardiology appointment for today 2 PM.', DATEADD(hour,-3,GETUTCDATE())),
            (@orgId, @c2, '+1 555 010 0002', 'Completed', 130, 'Asked about dental cleaning prices.', DATEADD(hour,-6,GETUTCDATE())),
            (@orgId, NULL, '+1 555 010 0099', 'Missed', 0, NULL, DATEADD(hour,-8,GETUTCDATE()));

            INSERT INTO KnowledgeBase (OrganizationId, Category, Title, Content, SortOrder) VALUES
            (@orgId, 'BusinessInfo', 'About us', 'Demo Clinic is a family medical clinic in Springfield offering consultations, cardiology and dental care.', 1),
            (@orgId, 'FAQ', 'Do you accept walk-ins?', 'We recommend booking an appointment, but walk-ins are accepted based on availability.', 2),
            (@orgId, 'Policy', 'Cancellation policy', 'Appointments can be cancelled or rescheduled free of charge up to 12 hours in advance.', 3),
            (@orgId, 'EmergencyRule', 'Emergencies', 'For medical emergencies, always advise the caller to hang up and dial 911.', 4);

            INSERT INTO AgentConfig (OrganizationId, Voice, Language, Greeting, TransferNumber, Enabled, EnabledToolsJson) VALUES
            (@orgId, 'aura-athena', 'en-US',
             N'Hi, thanks for calling Demo Clinic — you''re through to our AI assistant. How can I help?',
             '+1 555 010 0199', 1, '[""book_appointment"",""cancel_appointment"",""reschedule_appointment"",""quote_price"",""transfer_call""]');",
            new { orgId });

        SeedDemoPlan(db, orgId);
        SeedHistory(db, orgId);

        // The demo history is a year of calls, and the subscription above starts today. Left
        // unmarked they would all count as unbilled, so the dashboard would show a year of talk
        // time as "this period" and the first period close would bill the lot as overage. They are
        // stamped as already accounted for, which is what they are: history, not a debt.
        db.Execute(@"
            UPDATE cl SET cl.BilledPeriodEnd = s.CurrentPeriodStart
            FROM CallLogs cl
            JOIN OrganizationSubscriptions s ON s.OrganizationId = cl.OrganizationId
            WHERE cl.OrganizationId = @orgId
              AND cl.BilledPeriodEnd IS NULL
              AND cl.StartedAt < s.CurrentPeriodStart;",
            new { orgId });
    }

    /// <summary>
    /// A tier in the catalogue and the demo organization sitting on it.
    ///
    /// Seeded because an organization on no plan is no longer answered: the agent is only entitled
    /// to take calls for a customer who is on something (see <c>ICallEntitlementService</c>). Every
    /// other part of this demo is a working example, and a demo whose phone does not ring would be
    /// a puzzle rather than a starting point.
    ///
    /// It carries no Stripe price, which is right — nothing here should be collectable for. An
    /// operator publishes real tiers in the console; this one exists so a fresh install works.
    /// </summary>
    private static void SeedDemoPlan(SqlConnection db, int orgId)
    {
        db.Execute(@"
            DECLARE @planId INT = (SELECT TOP 1 Id FROM PricingPlans WHERE Name = 'Starter');

            IF @planId IS NULL
            BEGIN
                INSERT INTO PricingPlans
                    (Name, Description, Currency, Amount, BillingCycle, IncludedMinutes,
                     OverageRatePerMinute, SortOrder, IsActive)
                VALUES ('Starter', 'Demo tier — 500 AI minutes a month.', 'USD', 49.00, 'Monthly',
                        500, 0.1200, 1, 1);
                SET @planId = SCOPE_IDENTITY();
            END

            IF NOT EXISTS (SELECT 1 FROM OrganizationSubscriptions WHERE OrganizationId = @orgId)
            INSERT INTO OrganizationSubscriptions
                (OrganizationId, PlanId, PlanName, BillingCycle, Amount, Currency, StartedAt,
                 CurrentPeriodStart, CurrentPeriodEnd, IncludedMinutes, OverageRatePerMinute)
            SELECT @orgId, @planId, p.Name, p.BillingCycle, p.Amount, p.Currency, GETUTCDATE(),
                   GETUTCDATE(), DATEADD(month, 1, GETUTCDATE()), p.IncludedMinutes,
                   p.OverageRatePerMinute
            FROM PricingPlans p WHERE p.Id = @planId;",
            new { orgId });
    }

    /// <summary>Back-fills a year of calls and completed appointments so the dashboard's trends,
    /// talk-time balance and revenue chart have something to draw on a fresh install. Demo data
    /// only — it runs once, in the same block that creates the demo organization.</summary>
    private static void SeedHistory(SqlConnection db, int orgId)
    {
        db.Execute(@"
            DECLARE @c1 INT = (SELECT TOP 1 Id FROM Customers WHERE OrganizationId=@orgId ORDER BY Id);
            DECLARE @c2 INT = (SELECT Id FROM Customers WHERE OrganizationId=@orgId AND Name='Emma Wilson');
            DECLARE @s1 INT = (SELECT TOP 1 Id FROM Services WHERE OrganizationId=@orgId ORDER BY Id);
            DECLARE @s2 INT = (SELECT Id FROM Services WHERE OrganizationId=@orgId AND Name='Cardiology Check');
            DECLARE @staff INT = (SELECT TOP 1 Id FROM Users WHERE OrganizationId=@orgId);

            -- One row per day since the start of the year, up to today.
            DECLARE @day DATE = DATEFROMPARTS(YEAR(GETUTCDATE()), 1, 1);
            DECLARE @today DATE = CAST(GETUTCDATE() AS DATE);
            DECLARE @i INT = 0;

            WHILE @day <= @today
            BEGIN
                -- Sunday is closed, so no calls; weekdays are busier than Saturdays.
                DECLARE @dow INT = DATEPART(weekday, @day);
                DECLARE @calls INT = CASE WHEN @dow = 1 THEN 0 WHEN @dow = 7 THEN 2 ELSE 4 + (@i % 5) END;
                DECLARE @n INT = 0;

                WHILE @n < @calls
                BEGIN
                    -- Calls land between 09:00 and 17:00, clustered late morning.
                    DECLARE @hour INT = 9 + ((@i * 3 + @n * 2) % 8);
                    DECLARE @roll INT = (@i * 7 + @n * 13) % 10;
                    DECLARE @status NVARCHAR(30) =
                        CASE WHEN @roll < 7 THEN 'Completed' WHEN @roll < 9 THEN 'Transferred' ELSE 'Missed' END;

                    INSERT INTO CallLogs (OrganizationId, CustomerId, FromNumber, Status, DurationSeconds, Summary, StartedAt)
                    VALUES (@orgId,
                            CASE WHEN @roll % 3 = 0 THEN @c1 WHEN @roll % 3 = 1 THEN @c2 ELSE NULL END,
                            '+1 555 010 0' + RIGHT('000' + CAST(100 + @roll AS NVARCHAR(4)), 3),
                            @status,
                            CASE WHEN @status = 'Missed' THEN 0 ELSE 90 + (@roll * 37) % 260 END,
                            CASE WHEN @status = 'Missed' THEN NULL ELSE 'Caller enquiry handled by the AI receptionist.' END,
                            DATEADD(hour, @hour, CAST(@day AS DATETIME2)));
                    SET @n = @n + 1;
                END

                -- A couple of completed, paid appointments a week keeps the revenue chart honest.
                IF @dow IN (3, 5) AND @day < @today
                    INSERT INTO Appointments (OrganizationId, CustomerId, ServiceId, StaffUserId, StartAt, EndAt,
                                              Status, PaymentStatus, Amount, CreatedAt)
                    VALUES (@orgId, CASE WHEN @i % 2 = 0 THEN @c1 ELSE @c2 END,
                            CASE WHEN @i % 2 = 0 THEN @s2 ELSE @s1 END, @staff,
                            DATEADD(hour, 10, CAST(@day AS DATETIME2)), DATEADD(hour, 11, CAST(@day AS DATETIME2)),
                            'Completed', 'Paid', 60 + (@i % 6) * 25, DATEADD(day, -2, CAST(@day AS DATETIME2)));

                SET @day = DATEADD(day, 1, @day);
                SET @i = @i + 1;
            END",
            new { orgId }, commandTimeout: 120);

        // Two closures ahead of today so the dashboard's holiday card has something to warn about.
        db.Execute(@"
            INSERT INTO Holidays (OrganizationId, [Date], Name) VALUES
            (@orgId, DATEADD(day, 9, CAST(GETUTCDATE() AS DATE)), 'Staff training day'),
            (@orgId, DATEADD(day, 34, CAST(GETUTCDATE() AS DATE)), 'Public holiday — clinic closed');",
            new { orgId });
    }

    /// <summary>
    /// Brings a database from the Retell days onto the LiveKit names. All idempotent, and a database
    /// created fresh already has the new shape, so each one does nothing there.
    ///
    /// Nothing is dropped. The old Retell id columns and the RetellConnection row stay where they are,
    /// unread, as the record of what still exists on the Retell account; removing them is a separate,
    /// deliberate act once that account is closed.
    /// </summary>
    private static readonly string[] LiveKitMigrationStatements =
    [
        // The unique index filters on this column, which is what SQL Server will not rename under it.
        // It is rebuilt under the new name by CallMeteringStatements.
        """
        IF COL_LENGTH('CallLogs','RetellCallId') IS NOT NULL AND COL_LENGTH('CallLogs','ExternalCallId') IS NULL
        BEGIN
            IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_CallLogs_Org_RetellCallId')
                DROP INDEX UX_CallLogs_Org_RetellCallId ON CallLogs;
            EXEC sp_rename 'CallLogs.RetellCallId', 'ExternalCallId', 'COLUMN';
        END
        """,
        """
        IF COL_LENGTH('AgentConfig','RetellPhoneNumber') IS NOT NULL AND COL_LENGTH('AgentConfig','PhoneNumber') IS NULL
            EXEC sp_rename 'AgentConfig.RetellPhoneNumber', 'PhoneNumber', 'COLUMN';
        """,

        // Whoever was connected stays connected. Only when the column is first added: after that a
        // null means the operator disconnected them, which a restart must not undo.
        """
        IF COL_LENGTH('AgentConfig','AgentId') IS NULL
        BEGIN
            ALTER TABLE AgentConfig ADD AgentId NVARCHAR(100) NULL;
            IF COL_LENGTH('AgentConfig','RetellAgentId') IS NOT NULL
                EXEC('UPDATE AgentConfig SET AgentId = CONCAT(''frontly-org-'', OrganizationId) WHERE RetellAgentId IS NOT NULL');
        END
        """,

        // The number dialled is what says whose call it is, so one number can only ever be one
        // organization's. The save checks first, but that is a read, and two saves at the same moment can
        // both pass it. A hidden organization's number is nobody's, so it gives way. Live duplicates stop
        // this index being built, which is reported at startup.
        """
        UPDATE ac SET PhoneNumber = NULL
        FROM AgentConfig ac
        JOIN Organizations o ON o.Id = ac.OrganizationId
        WHERE o.IsDeleted = 1 AND ac.PhoneNumber IS NOT NULL
          AND EXISTS (SELECT 1 FROM AgentConfig other
                      WHERE other.PhoneNumber = ac.PhoneNumber AND other.OrganizationId <> ac.OrganizationId);
        """,
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AgentConfig_PhoneNumber')
           AND NOT EXISTS (SELECT 1 FROM AgentConfig WHERE PhoneNumber IS NOT NULL
                           GROUP BY PhoneNumber HAVING COUNT(*) > 1)
        CREATE UNIQUE INDEX UX_AgentConfig_PhoneNumber
        ON AgentConfig (PhoneNumber)
        WHERE PhoneNumber IS NOT NULL;
        """,

        // Each tenant keeps the closest match to the voice their callers know.
        """
        UPDATE AgentConfig SET Voice = CASE
                WHEN Voice = 'Grace' OR Voice LIKE '%-Grace' THEN 'aura-athena'
                WHEN Voice = 'Ashley' OR Voice LIKE '%-Ashley' THEN 'aura-thalia'
                WHEN Voice = 'Chloe' OR Voice LIKE '%-Chloe' THEN 'aura-andromeda'
                WHEN Voice = 'Nico' OR Voice LIKE '%-Nico' THEN 'aura-odysseus'
                ELSE Voice END
        WHERE Voice = 'Grace' OR Voice LIKE '%-Grace' OR Voice = 'Ashley' OR Voice LIKE '%-Ashley'
           OR Voice = 'Chloe' OR Voice LIKE '%-Chloe' OR Voice = 'Nico' OR Voice LIKE '%-Nico';
        """,
    ];

    /// <summary>
    /// What makes a call's minutes countable exactly once.
    ///
    /// Separate statements rather than one batch, for the usual reason: a column added by an
    /// earlier statement is not visible to a later one inside the same batch. Separate from
    /// <see cref="Schema"/> as well, because the backfill reads the closed billing periods that
    /// <see cref="Shared.BillingSchema"/> creates.
    /// </summary>
    private static readonly string[] CallMeteringStatements =
    [
        // Any duplicate already on record was created by the race the index below closes, so it is
        // one call that has been counted twice. The first row of each set is kept — it carries the
        // original StartedAt and whatever the intent worker has since attached to it — and the rest
        // are soft-deleted, which takes them out of every minute total from here on. Periods
        // already closed keep the figures they were closed with; those are historical facts, and
        // re-opening them is not this migration's business.
        //
        // It has to run before the index is built, or the CREATE would fail on the very data it
        // exists to prevent and take startup down with it.
        """
        UPDATE cl SET IsDeleted = 1
        FROM CallLogs cl
        JOIN (
            SELECT Id, ROW_NUMBER() OVER (
                       PARTITION BY OrganizationId, ExternalCallId ORDER BY Id) AS Seq
            FROM CallLogs
            WHERE ExternalCallId IS NOT NULL AND IsDeleted = 0
        ) ranked ON ranked.Id = cl.Id
        WHERE ranked.Seq > 1;
        """,

        // The agent's report and LiveKit's webhook both describe the same call, and can be in flight
        // at once. Deduplication is a read-then-insert, so both can pass the existence check and both
        // insert — and the customer would be billed for the call twice. This is the guard the Stripe
        // payment path already has (UX_OrgPayments_StripeInvoice).
        //
        // Filtered to match what the application calls a duplicate exactly: ExternalCallId is null
        // for anything the voice platform did not create, and a soft-deleted row must not block the
        // same call being recorded again. Keyed on the organization too — the id is only unique within one.
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_CallLogs_Org_ExternalCallId')
        CREATE UNIQUE INDEX UX_CallLogs_Org_ExternalCallId
        ON CallLogs (OrganizationId, ExternalCallId)
        WHERE ExternalCallId IS NOT NULL AND IsDeleted = 0;
        """,

        // The billing period a call's minutes were counted into, named by that period's end.
        //
        // Minutes used to be totalled purely by StartedAt falling inside the window being closed,
        // which silently lost any row that arrived after that close had run: a call still in
        // progress at a period boundary, or a batch recorded long afterwards. The
        // unique index on (OrganizationId, PeriodEnd) then made every re-close a no-op, so those
        // minutes were never billed to anybody.
        //
        // Stamping the row makes "counted" a property of the call rather than of the clock. NULL
        // means not yet counted, so a late arrival is swept into the next close instead of being
        // lost. A closed period stays a historical fact — nothing is ever re-opened.
        //
        // The backfill is inside the same IF, so it runs exactly once, on the deployment that adds
        // the column: every call that falls within a period already closed is marked as counted by
        // that period. Without it the first close after this ships would sweep up each customer's
        // entire call history and bill them for all of it. Anything after the last closed period
        // is left NULL, which is exactly right — it is in the window still running.
        """
        IF COL_LENGTH('CallLogs','BilledPeriodEnd') IS NULL
        BEGIN
            ALTER TABLE CallLogs ADD BilledPeriodEnd DATETIME2 NULL;

            IF OBJECT_ID('OrganizationUsagePeriods') IS NOT NULL
            EXEC('
                UPDATE cl SET cl.BilledPeriodEnd = already.PeriodEnd
                FROM CallLogs cl
                CROSS APPLY (
                    SELECT MIN(up.PeriodEnd) AS PeriodEnd
                    FROM OrganizationUsagePeriods up
                    WHERE up.OrganizationId = cl.OrganizationId
                      AND up.PeriodEnd > cl.StartedAt
                ) already
                WHERE cl.BilledPeriodEnd IS NULL AND already.PeriodEnd IS NOT NULL;');
        END
        """,

        // The close claims rows with this; the live usage figure counts them. Both ask the same
        // question — which of this tenant's calls have not been billed yet — so both want this index.
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallLogs_Org_Unbilled')
        CREATE INDEX IX_CallLogs_Org_Unbilled
        ON CallLogs (OrganizationId, BilledPeriodEnd, StartedAt)
        INCLUDE (DurationSeconds, IsDeleted);
        """,

        // The Calls list reads in exactly this order, so each page is a seek to where the last one
        // ended, and the included columns are every one a row of that list shows.
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallLogs_Org_Started')
        CREATE INDEX IX_CallLogs_Org_Started
        ON CallLogs (OrganizationId, StartedAt DESC, Id DESC)
        INCLUDE (CustomerId, FromNumber, Status, DurationSeconds)
        WHERE IsDeleted = 0;
        """,

        // A call answered during a free trial, which is never billed.
        //
        // The trial promises "answering at no charge", but its calls used to be left unbilled like
        // any other — so the first period closed after the customer took out a plan claimed them
        // all, spending the allowance they had just bought (or charging overage) on minutes that
        // were meant to be free. The flag is set when the call is recorded (CallRepository), from
        // the trial window at that moment, because the window itself is not history: granting a
        // new trial overwrites it.
        //
        // The backfill runs once, with the column, over calls not yet on any bill that fall inside
        // each organization's recorded trial. Billed calls are left alone — a closed period is a
        // historical fact.
        """
        IF COL_LENGTH('CallLogs','IsTrial') IS NULL
        BEGIN
            ALTER TABLE CallLogs ADD IsTrial BIT NOT NULL DEFAULT 0;

            EXEC('
                UPDATE cl SET cl.IsTrial = 1
                FROM CallLogs cl
                JOIN Organizations o ON o.Id = cl.OrganizationId
                WHERE cl.BilledPeriodEnd IS NULL
                  AND o.TrialEndsAt IS NOT NULL
                  AND cl.StartedAt < o.TrialEndsAt
                  AND cl.StartedAt >= ISNULL(o.TrialStartedAt, cl.StartedAt);');
        END
        """,
    ];

    private const string Schema = @"
IF OBJECT_ID('Organizations') IS NULL
CREATE TABLE Organizations (
    Id INT IDENTITY PRIMARY KEY,
    Name NVARCHAR(200) NOT NULL,
    Industry NVARCHAR(100) NOT NULL DEFAULT '',
    Logo NVARCHAR(500) NULL,
    Address NVARCHAR(500) NULL,
    Phone NVARCHAR(50) NULL,
    Email NVARCHAR(256) NULL,
    Currency NVARCHAR(10) NOT NULL DEFAULT 'USD',
    TaxRate DECIMAL(5,2) NOT NULL DEFAULT 0,
    Timezone NVARCHAR(100) NOT NULL DEFAULT 'UTC',
    BusinessHoursJson NVARCHAR(MAX) NULL,
    MaxConcurrentAppointments INT NOT NULL DEFAULT 1,
    ProductsEnabled BIT NOT NULL DEFAULT 1,
    OnboardingCompleted BIT NOT NULL DEFAULT 0,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF COL_LENGTH('Organizations','MaxConcurrentAppointments') IS NULL
ALTER TABLE Organizations ADD MaxConcurrentAppointments INT NOT NULL DEFAULT 1;

-- Account enable/disable, owned by the super admin console. Declared here too so the API can
-- read it whichever app starts first (see database/03_platform.sql).
IF COL_LENGTH('Organizations','IsActive') IS NULL
ALTER TABLE Organizations ADD IsActive BIT NOT NULL DEFAULT 1;
IF COL_LENGTH('Organizations','SuspendedAt') IS NULL
ALTER TABLE Organizations ADD SuspendedAt DATETIME2 NULL;
IF COL_LENGTH('Organizations','SuspendedReason') IS NULL
ALTER TABLE Organizations ADD SuspendedReason NVARCHAR(500) NULL;

IF OBJECT_ID('Users') IS NULL
CREATE TABLE Users (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    FullName NVARCHAR(200) NOT NULL,
    Email NVARCHAR(256) NOT NULL,
    PasswordHash NVARCHAR(500) NOT NULL,
    Role NVARCHAR(50) NOT NULL DEFAULT 'ReadOnly',
    EmailVerified BIT NOT NULL DEFAULT 0,
    MfaEnabled BIT NOT NULL DEFAULT 0,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Users_Email')
CREATE UNIQUE INDEX IX_Users_Email ON Users(Email) WHERE IsDeleted = 0;

IF OBJECT_ID('RefreshTokens') IS NULL
CREATE TABLE RefreshTokens (
    Id INT IDENTITY PRIMARY KEY,
    UserId INT NOT NULL REFERENCES Users(Id),
    Token NVARCHAR(500) NOT NULL,
    ExpiresAt DATETIME2 NOT NULL,
    Revoked BIT NOT NULL DEFAULT 0,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE()
);

-- Sessions that predate the Keep me signed in choice were all persistent, so the default keeps
-- them signed in rather than ending them at the next browser restart.
IF COL_LENGTH('RefreshTokens','Persistent') IS NULL
ALTER TABLE RefreshTokens ADD Persistent BIT NOT NULL DEFAULT 1;

IF OBJECT_ID('Customers') IS NULL
CREATE TABLE Customers (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    Name NVARCHAR(200) NOT NULL,
    Phone NVARCHAR(50) NOT NULL,
    Email NVARCHAR(256) NULL,
    Address NVARCHAR(500) NULL,
    Notes NVARCHAR(MAX) NULL,
    FirstVisit DATETIME2 NULL,
    LastVisit DATETIME2 NULL,
    TotalVisits INT NOT NULL DEFAULT 0,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Customers_Org_Phone')
CREATE INDEX IX_Customers_Org_Phone ON Customers(OrganizationId, Phone);
-- The customer list reads in exactly this order, so each page is a seek to where the last one
-- ended. Name/Phone/Email ride along so a search is answered from the index alone.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Customers_Org_LastVisit')
CREATE INDEX IX_Customers_Org_LastVisit ON Customers(OrganizationId, LastVisit DESC, Id DESC)
    INCLUDE (Name, Phone, Email) WHERE IsDeleted = 0;

IF OBJECT_ID('Services') IS NULL
CREATE TABLE Services (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    Name NVARCHAR(200) NOT NULL,
    Description NVARCHAR(MAX) NULL,
    DurationMinutes INT NOT NULL DEFAULT 30,
    MinPrice DECIMAL(18,2) NOT NULL DEFAULT 0,
    MaxPrice DECIMAL(18,2) NOT NULL DEFAULT 0,
    IsEmergency BIT NOT NULL DEFAULT 0,
    IsAvailable BIT NOT NULL DEFAULT 1,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);

IF OBJECT_ID('Products') IS NULL
CREATE TABLE Products (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    Name NVARCHAR(200) NOT NULL,
    Sku NVARCHAR(100) NULL,
    Description NVARCHAR(MAX) NULL,
    Category NVARCHAR(100) NULL,
    Price DECIMAL(18,2) NOT NULL DEFAULT 0,
    Quantity INT NOT NULL DEFAULT 0,
    IsAvailable BIT NOT NULL DEFAULT 1,
    IsActive BIT NOT NULL DEFAULT 1,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);

IF OBJECT_ID('Appointments') IS NULL
CREATE TABLE Appointments (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    CustomerId INT NOT NULL REFERENCES Customers(Id),
    ServiceId INT NULL REFERENCES Services(Id),
    StaffUserId INT NULL REFERENCES Users(Id),
    StartAt DATETIME2 NOT NULL,
    EndAt DATETIME2 NOT NULL,
    Status NVARCHAR(30) NOT NULL DEFAULT 'Scheduled',
    PaymentStatus NVARCHAR(30) NOT NULL DEFAULT 'Unpaid',
    Amount DECIMAL(18,2) NOT NULL DEFAULT 0,
    Notes NVARCHAR(MAX) NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    ModifiedAt DATETIME2 NULL,
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Appointments_Org_Start')
CREATE INDEX IX_Appointments_Org_Start ON Appointments(OrganizationId, StartAt) INCLUDE (Status);

-- Field-service support (plumbers, electricians, HVAC, locksmiths, cleaners)
IF COL_LENGTH('Appointments','ServiceAddress') IS NULL ALTER TABLE Appointments ADD ServiceAddress NVARCHAR(500) NULL;
IF COL_LENGTH('Appointments','IsEmergency') IS NULL ALTER TABLE Appointments ADD IsEmergency BIT NOT NULL DEFAULT 0;
-- Where the address a caller gives is checked against (see BusinessLocations below). Both are
-- null on every booking taken without an address, and on every organization that has set no
-- coverage areas — which is what keeps this additive for tenants who never use it.
IF COL_LENGTH('Appointments','AreaStatus') IS NULL ALTER TABLE Appointments ADD AreaStatus NVARCHAR(20) NULL;
IF COL_LENGTH('Appointments','ServiceLocationJson') IS NULL ALTER TABLE Appointments ADD ServiceLocationJson NVARCHAR(MAX) NULL;


-- Who is handling the appointment (see the Employees table below). Nullable: bookings taken
-- before the roster existed keep no assignment, and the availability rules account for them.
IF COL_LENGTH('Appointments','EmployeeId') IS NULL ALTER TABLE Appointments ADD EmployeeId INT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Appointments_Org_Employee_Start')
CREATE INDEX IX_Appointments_Org_Employee_Start ON Appointments(OrganizationId, EmployeeId, StartAt) INCLUDE (EndAt, Status, IsDeleted);
-- ---------------------------------------------------------------- team roster
-- The people a caller can actually be booked with. Capacity for a slot is how many of them
-- are on duty and free at that moment, which is what allows two 12:00 appointments when two
-- employees are working and refuses both when neither is. An organization with no rows here
-- falls back to Organizations.MaxConcurrentAppointments, so this is additive.
IF OBJECT_ID('Employees') IS NULL
CREATE TABLE Employees (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    Name NVARCHAR(200) NOT NULL,
    JobTitle NVARCHAR(150) NULL,
    Phone NVARCHAR(50) NULL,
    Email NVARCHAR(256) NULL,
    WorkingHoursJson NVARCHAR(MAX) NULL,               -- same shape as Organizations.BusinessHoursJson; NULL = follow the business hours
    IsActive BIT NOT NULL DEFAULT 1,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    ModifiedAt DATETIME2 NULL,
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Employees_Org')
CREATE INDEX IX_Employees_Org ON Employees(OrganizationId) INCLUDE (IsActive);

-- Days an employee is away. Inclusive of both ends, local calendar dates.
IF OBJECT_ID('EmployeeTimeOff') IS NULL
CREATE TABLE EmployeeTimeOff (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    EmployeeId INT NOT NULL REFERENCES Employees(Id),
    StartDate DATE NOT NULL,
    EndDate DATE NOT NULL,
    Reason NVARCHAR(200) NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_EmployeeTimeOff_Org_Employee')
CREATE INDEX IX_EmployeeTimeOff_Org_Employee ON EmployeeTimeOff(OrganizationId, EmployeeId, StartDate);


-- ------------------------------------------------------------- coverage areas
-- One row per branch: where it is, and how far it will travel from there. The AI checks the
-- address a caller gives against these before it books, so a job an hour outside the nearest
-- branch is caught on the phone rather than on the day. No rows = no coverage rules at all.
IF OBJECT_ID('BusinessLocations') IS NULL
CREATE TABLE BusinessLocations (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    Name NVARCHAR(150) NOT NULL,
    CountryCode NVARCHAR(2) NOT NULL,                  -- ISO 3166-1 alpha-2
    CountryName NVARCHAR(100) NOT NULL,
    City NVARCHAR(150) NOT NULL,
    Latitude FLOAT NOT NULL,                           -- resolved server-side from the city
    Longitude FLOAT NOT NULL,
    CoverageRadiusMiles FLOAT NOT NULL DEFAULT 10,
    CoversEntireCity BIT NOT NULL DEFAULT 0,
    IsActive BIT NOT NULL DEFAULT 1,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    ModifiedAt DATETIME2 NULL,
    IsDeleted BIT NOT NULL DEFAULT 0
);
-- The rectangle OpenStreetMap draws around the city. That, not the city name, is what a branch
-- covering its whole city is measured against: an address in London reports its city as City of
-- Westminster, so no name comparison would ever put the two together. Nullable, because rows
-- written before this existed fall back to comparing names.
IF COL_LENGTH('BusinessLocations','BoundsSouth') IS NULL
ALTER TABLE BusinessLocations ADD BoundsSouth FLOAT NULL, BoundsNorth FLOAT NULL, BoundsWest FLOAT NULL, BoundsEast FLOAT NULL;
-- State or county: the only thing telling two identically named cities apart.
IF COL_LENGTH('BusinessLocations','Region') IS NULL
ALTER TABLE BusinessLocations ADD Region NVARCHAR(150) NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_BusinessLocations_Org')
CREATE INDEX IX_BusinessLocations_Org ON BusinessLocations(OrganizationId) INCLUDE (IsActive);

IF OBJECT_ID('CallLogs') IS NULL
CREATE TABLE CallLogs (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    CustomerId INT NULL REFERENCES Customers(Id),
    ExternalCallId NVARCHAR(100) NULL,
    FromNumber NVARCHAR(50) NOT NULL,
    Direction NVARCHAR(20) NOT NULL DEFAULT 'Inbound',
    Status NVARCHAR(30) NOT NULL DEFAULT 'Completed',
    DurationSeconds INT NOT NULL DEFAULT 0,
    Transcript NVARCHAR(MAX) NULL,
    RecordingUrl NVARCHAR(1000) NULL,
    Summary NVARCHAR(MAX) NULL,
    StartedAt DATETIME2 NOT NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);

-- Marks calls whose transcript has already been mined for caller intent
-- (transferred-call follow-up). NULL = not yet processed by the intent worker.
IF COL_LENGTH('CallLogs','IntentProcessedAt') IS NULL
ALTER TABLE CallLogs ADD IntentProcessedAt DATETIME2 NULL;

-- Suggested actions extracted from a transferred call's transcript (SRS §15/§19).
-- A human confirms or dismisses these; the AI never books directly from a transfer.
IF OBJECT_ID('CallActionSuggestions') IS NULL
CREATE TABLE CallActionSuggestions (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    CallLogId INT NOT NULL REFERENCES CallLogs(Id),
    Action NVARCHAR(20) NOT NULL,                      -- Book | Cancel | Reschedule | None
    Confidence NVARCHAR(10) NOT NULL DEFAULT 'low',    -- low | medium | high
    CustomerName NVARCHAR(200) NULL,
    Phone NVARCHAR(50) NULL,
    ServiceName NVARCHAR(200) NULL,
    StartAtLocal DATETIME2 NULL,                        -- proposed local start (book / reschedule)
    Reasoning NVARCHAR(MAX) NULL,
    Status NVARCHAR(20) NOT NULL DEFAULT 'Pending',    -- Pending | Confirmed | Dismissed | Failed
    ResultAppointmentId INT NULL,
    ResolvedByUserId INT NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    ResolvedAt DATETIME2 NULL
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_CallActionSuggestions_Org_Status')
CREATE INDEX IX_CallActionSuggestions_Org_Status ON CallActionSuggestions(OrganizationId, Status);

-- Dates the business is closed, overriding Organizations.BusinessHoursJson for that day.
-- Fed into the AI prompt and knowledge base, and enforced by the live booking tools.
IF OBJECT_ID('Holidays') IS NULL
CREATE TABLE Holidays (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    [Date] DATE NOT NULL,
    Name NVARCHAR(200) NOT NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Holidays_Org_Date')
CREATE UNIQUE INDEX IX_Holidays_Org_Date ON Holidays(OrganizationId, [Date]) WHERE IsDeleted = 0;


-- ------------------------------------------------------- notifications
-- Browsers that asked to be told when the diary changes. Web Push, so a booking taken at 2am
-- reaches the owner's phone with the dashboard shut and without costing anything to send.
IF OBJECT_ID('PushDevices') IS NULL
CREATE TABLE PushDevices (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    UserId INT NOT NULL REFERENCES Users(Id),
    Endpoint NVARCHAR(500) NOT NULL,
    P256dh NVARCHAR(200) NOT NULL,
    Auth NVARCHAR(100) NOT NULL,
    Label NVARCHAR(200) NULL,
    UrgentOnly BIT NOT NULL DEFAULT 0,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    LastNotifiedAt DATETIME2 NULL,
    FailureCount INT NOT NULL DEFAULT 0,
    IsDeleted BIT NOT NULL DEFAULT 0
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_PushDevices_Endpoint')
CREATE UNIQUE INDEX IX_PushDevices_Endpoint ON PushDevices(Endpoint) WHERE IsDeleted = 0;

-- Things that happened unattended, and whether anyone has since looked. Urgent rows are chased
-- (re-notified) until AcknowledgedAt is set, which is what stops a missed emergency staying missed.
IF OBJECT_ID('Alerts') IS NULL
CREATE TABLE Alerts (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    Kind NVARCHAR(40) NOT NULL,
    Severity NVARCHAR(20) NOT NULL DEFAULT 'Info',
    Title NVARCHAR(200) NOT NULL,
    Body NVARCHAR(500) NOT NULL,
    Url NVARCHAR(300) NULL,
    AppointmentId INT NULL,
    AcknowledgedAt DATETIME2 NULL,
    AcknowledgedByUserId INT NULL,
    NotifiedCount INT NOT NULL DEFAULT 0,
    LastNotifiedAt DATETIME2 NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE()
);
-- The escalation worker's query: unacknowledged urgent rows, oldest first.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Alerts_Pending')
CREATE INDEX IX_Alerts_Pending ON Alerts(AcknowledgedAt, Severity, LastNotifiedAt) INCLUDE (OrganizationId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Alerts_Org_Created')
CREATE INDEX IX_Alerts_Org_Created ON Alerts(OrganizationId, CreatedAt DESC);

IF OBJECT_ID('KnowledgeBase') IS NULL
CREATE TABLE KnowledgeBase (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    Category NVARCHAR(50) NOT NULL DEFAULT 'FAQ',
    Title NVARCHAR(300) NOT NULL,
    Content NVARCHAR(MAX) NOT NULL,
    SortOrder INT NOT NULL DEFAULT 0,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    ModifiedAt DATETIME2 NULL,
    IsDeleted BIT NOT NULL DEFAULT 0
);

IF OBJECT_ID('AgentConfig') IS NULL
CREATE TABLE AgentConfig (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL UNIQUE REFERENCES Organizations(Id),
    Voice NVARCHAR(100) NOT NULL DEFAULT 'aura-athena',
    Language NVARCHAR(20) NOT NULL DEFAULT 'en-US',
    Greeting NVARCHAR(1000) NOT NULL DEFAULT '',
    TransferNumber NVARCHAR(50) NULL,
    AgentId NVARCHAR(100) NULL,
    PhoneNumber NVARCHAR(50) NULL,
    LastSyncedAt DATETIME2 NULL,
    Enabled BIT NOT NULL DEFAULT 1,
    EnabledToolsJson NVARCHAR(MAX) NOT NULL DEFAULT '[]',
    ModifiedAt DATETIME2 NULL
);

IF COL_LENGTH('AgentConfig','LastSyncedAt') IS NULL ALTER TABLE AgentConfig ADD LastSyncedAt DATETIME2 NULL;

IF OBJECT_ID('TimelineEvents') IS NULL
CREATE TABLE TimelineEvents (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL REFERENCES Organizations(Id),
    CustomerId INT NOT NULL REFERENCES Customers(Id),
    EventType NVARCHAR(50) NOT NULL,
    Notes NVARCHAR(MAX) NULL,
    Source NVARCHAR(30) NOT NULL DEFAULT 'System',
    UserId INT NULL,
    OccurredAt DATETIME2 NOT NULL DEFAULT GETUTCDATE()
);

IF OBJECT_ID('AuditLogs') IS NULL
CREATE TABLE AuditLogs (
    Id INT IDENTITY PRIMARY KEY,
    OrganizationId INT NOT NULL,
    UserId INT NULL,
    Action NVARCHAR(200) NOT NULL,
    Details NVARCHAR(MAX) NULL,
    IpAddress NVARCHAR(64) NULL,
    CreatedAt DATETIME2 NOT NULL DEFAULT GETUTCDATE()
);

-- Single platform-wide LiveKit connection (one project for every tenant).
-- Managed centrally by SuperAdmin; empty fields fall back to appsettings (LiveKit:*).
IF OBJECT_ID('LiveKitConnection') IS NULL
CREATE TABLE LiveKitConnection (
    Id INT IDENTITY PRIMARY KEY,
    Url NVARCHAR(300) NULL,
    ApiKey NVARCHAR(300) NULL,
    ApiSecret NVARCHAR(300) NULL,
    DefaultVoiceId NVARCHAR(100) NULL,
    ModifiedAt DATETIME2 NULL,
    ModifiedByUserId INT NULL
);

-- Platform-wide wording of the AI system prompt, edited in the super admin console. One row for
-- the whole platform: a change here re-tunes every tenant's agent. A NULL section means the built-in
-- default (PromptDefaults) is used, so clearing a box restores it.
IF OBJECT_ID('PromptTemplate') IS NULL
CREATE TABLE PromptTemplate (
    Id INT IDENTITY PRIMARY KEY,
    Persona NVARCHAR(MAX) NULL,
    CoreRules NVARCHAR(MAX) NULL,
    TriageState NVARCHAR(MAX) NULL,
    SchedulingState NVARCHAR(MAX) NULL,
    FieldSchedulingState NVARCHAR(MAX) NULL,
    BookingState NVARCHAR(MAX) NULL,
    ExistingBookingState NVARCHAR(MAX) NULL,
    ModifiedAt DATETIME2 NULL,
    ModifiedByUserId INT NULL
);

-- Upgrade path from the single-prompt agent. The old call-shape and tool-policy columns are left in
-- place, unread, rather than dropped: an operator's saved wording is kept to copy from, not lost.
IF COL_LENGTH('PromptTemplate','TriageState') IS NULL
ALTER TABLE PromptTemplate ADD TriageState NVARCHAR(MAX) NULL, SchedulingState NVARCHAR(MAX) NULL,
    FieldSchedulingState NVARCHAR(MAX) NULL, BookingState NVARCHAR(MAX) NULL, ExistingBookingState NVARCHAR(MAX) NULL;
";
}
