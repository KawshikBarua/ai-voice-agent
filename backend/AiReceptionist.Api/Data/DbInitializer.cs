using System.Text.RegularExpressions;
using AiReceptionist.Api.Common;
using AiReceptionist.Shared;
using Dapper;
using Npgsql;

namespace AiReceptionist.Api.Data;

/// <summary>Creates the database, schema and demo seed data on startup (idempotent).</summary>
public static class DbInitializer
{
    public static void Initialize(IConfiguration configuration, ILogger logger, bool isDevelopment)
    {
        var masterCs = configuration.GetConnectionString("Master");
        var aidbCs = configuration.GetConnectionString("AiDB")!;

        // A managed host hands out one pre-made database and no right to create another, so an
        // empty Master string means "the database already exists — use it". Otherwise Master is a
        // connection to the server's maintenance database (usually "postgres").
        if (!string.IsNullOrWhiteSpace(masterCs))
            EnsureDatabaseExists(masterCs, aidbCs, logger);

        using var db = new NpgsqlConnection(aidbCs);
        db.Open();

        // Every table, index and constraint, shared with the super admin console (see DatabaseSchema).
        SchemaRunner.Apply(db);

        var orgCount = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Organizations");
        if (orgCount == 0)
        {
            Seed(db, SeedPassword(configuration, "Seed:AdminPassword", "Admin123!", isDevelopment, logger));
            logger.LogInformation("Database seeded with demo organization.");
        }

        // One-time cleanup: canonicalize stored phone numbers (idempotent).
        db.Execute(@"
            UPDATE Customers SET Phone = regexp_replace(Phone, '[ ()-]', '', 'g')
            WHERE Phone ~ '[ ()-]'");

        // Seed the single central LiveKit connection from appsettings on first run, so an
        // existing appsettings-based setup moves into the database with no manual step.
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
                    ApiSecret = SecretProtector.Protect(configuration, configuration["LiveKit:ApiSecret"]),
                    DefaultVoiceId = configuration["LiveKit:DefaultVoiceId"],
                });
            logger.LogInformation("Seeded central LiveKit connection from appsettings.");
        }

        // Ensure a SuperAdmin exists (platform operator).
        var superAdmins = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Users WHERE Role = 'SuperAdmin' AND NOT IsDeleted");
        var firstOrgId = db.ExecuteScalar<int?>("SELECT Id FROM Organizations ORDER BY Id LIMIT 1");
        if (superAdmins == 0 && firstOrgId.HasValue)
        {
            var superHash = BCrypt.Net.BCrypt.HashPassword(
                SeedPassword(configuration, "Seed:SuperAdminPassword", "Super123!", isDevelopment, logger));
            db.Execute(@"
                INSERT INTO Users (OrganizationId, FullName, Email, PasswordHash, Role, EmailVerified)
                VALUES (@orgId, 'Platform Admin', 'superadmin@demo.com', @superHash, 'SuperAdmin', true);",
                new { orgId = firstOrgId.Value, superHash });
            logger.LogInformation("Seeded SuperAdmin user superadmin@demo.com.");
        }

        logger.LogInformation("Database is ready.");
    }

    /// <summary>Creates the application database when it does not exist yet. PostgreSQL has no
    /// CREATE DATABASE IF NOT EXISTS, and CREATE DATABASE cannot run inside a transaction or take a
    /// parameter, so the name is checked first and validated before it is put into the statement.</summary>
    private static void EnsureDatabaseExists(string masterCs, string aidbCs, ILogger logger)
    {
        var name = new NpgsqlConnectionStringBuilder(aidbCs).Database;
        if (string.IsNullOrWhiteSpace(name) || !Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]{0,62}$"))
            throw new InvalidOperationException(
                $"The AiDB connection string's database name '{name}' must be letters, digits and underscores.");

        using var master = new NpgsqlConnection(masterCs);
        if (master.ExecuteScalar<int>("SELECT COUNT(*) FROM pg_database WHERE datname = @name", new { name }) > 0)
            return;

        master.Execute($"CREATE DATABASE \"{name}\" ENCODING 'UTF8'");
        logger.LogInformation("Created database {Database}.", name);
    }

    /// <summary>The demo accounts' passwords are in this repository, which is fine on a developer's
    /// machine and an open door anywhere else — the SuperAdmin one can read and replace the LiveKit
    /// keys. So the documented defaults apply in Development only; elsewhere an unconfigured account
    /// gets a random password nobody knows.</summary>
    public static string SeedPassword(IConfiguration configuration, string key, string developmentDefault,
        bool isDevelopment, ILogger logger)
    {
        if (configuration[key] is { Length: > 0 } configured) return configured;
        if (isDevelopment) return developmentDefault;

        logger.LogWarning(
            "{Key} is not set, so the seeded account was given a random password. Set it before the " +
            "first start, or use the password reset flow.", key);
        return Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
    }

    private static void Seed(NpgsqlConnection db, string adminPassword)
    {
        var orgId = db.ExecuteScalar<int>(@"
            INSERT INTO Organizations (Name, Industry, Address, Phone, Email, Currency, Timezone, BusinessHoursJson, ProductsEnabled, OnboardingCompleted)
            VALUES ('Demo Clinic', 'Medical Clinic', '123 Main Street, Springfield', '+1 555 010 0100',
                    'hello@democlinic.com', 'USD', 'America/New_York',
                    '{""mon-fri"":""09:00-17:00"",""sat"":""10:00-14:00"",""sun"":""closed""}', true, true)
            RETURNING Id;");

        var hash = BCrypt.Net.BCrypt.HashPassword(adminPassword);
        db.Execute(@"
            INSERT INTO Users (OrganizationId, FullName, Email, PasswordHash, Role, EmailVerified)
            VALUES (@orgId, 'Victoria Adams', 'admin@demo.com', @hash, 'OrgAdmin', true);",
            new { orgId, hash });

        db.Execute(@"
            INSERT INTO Services (OrganizationId, Name, Description, DurationMinutes, MinPrice, MaxPrice, IsEmergency) VALUES
            (@orgId, 'Consultation', 'General consultation with a specialist', 30, 50, 80, false),
            (@orgId, 'Cardiology Check', 'Full cardiology screening', 40, 120, 180, false),
            (@orgId, 'Dental Cleaning', 'Routine dental cleaning', 60, 90, 120, false),
            (@orgId, 'Emergency Visit', 'Same-day urgent visit', 30, 150, 250, true);",
            new { orgId });

        db.Execute(@"
            INSERT INTO Products (OrganizationId, Name, Sku, Category, Price, Quantity) VALUES
            (@orgId, 'Ibuprofen 200mg', 'MED-001', 'Medication', 8.50, 120),
            (@orgId, 'Vitamin B12', 'MED-002', 'Supplement', 12.00, 80),
            (@orgId, 'Faringosept', 'MED-003', 'Medication', 6.75, 60);",
            new { orgId });

        db.Execute(@"
            INSERT INTO Customers (OrganizationId, Name, Phone, Email, FirstVisit, LastVisit, TotalVisits) VALUES
            (@orgId, 'John Carter', '+1 555 010 0001', 'john.carter@mail.com', (now() AT TIME ZONE 'utc') - interval '6 months', (now() AT TIME ZONE 'utc') - interval '10 days', 5),
            (@orgId, 'Emma Wilson', '+1 555 010 0002', 'emma.w@mail.com', (now() AT TIME ZONE 'utc') - interval '3 months', (now() AT TIME ZONE 'utc') - interval '2 days', 3),
            (@orgId, 'Liam Brooks', '+1 555 010 0003', NULL, (now() AT TIME ZONE 'utc') - interval '1 month', NULL, 1);",
            new { orgId });

        var ids = DemoIds(db, orgId);

        db.Execute(@"
            INSERT INTO Appointments (OrganizationId, CustomerId, ServiceId, StaffUserId, StartAt, EndAt, Status, PaymentStatus, Amount, Notes) VALUES
            (@orgId, @c1, @s2, @staff, date_trunc('day', now() AT TIME ZONE 'utc') + interval '14 hours', date_trunc('day', now() AT TIME ZONE 'utc') + interval '15 hours', 'Confirmed', 'Paid', 150, 'Cardiologist – Dr. Richard Michels'),
            (@orgId, @c2, @s1, @staff, date_trunc('day', now() AT TIME ZONE 'utc') + interval '11 hours', date_trunc('day', now() AT TIME ZONE 'utc') + interval '12 hours', 'Scheduled', 'Unpaid', 65, 'Dentist – Dr. Marie Jordan'),
            (@orgId, @c1, @s1, @staff, (now() AT TIME ZONE 'utc') + interval '2 days', (now() AT TIME ZONE 'utc') + interval '2 days 30 minutes', 'Scheduled', 'Unpaid', 50, NULL);

            INSERT INTO CallLogs (OrganizationId, CustomerId, FromNumber, Status, DurationSeconds, Summary, StartedAt) VALUES
            (@orgId, @c1, '+1 555 010 0001', 'Completed', 245, 'Booked cardiology appointment for today 2 PM.', (now() AT TIME ZONE 'utc') - interval '3 hours'),
            (@orgId, @c2, '+1 555 010 0002', 'Completed', 130, 'Asked about dental cleaning prices.', (now() AT TIME ZONE 'utc') - interval '6 hours'),
            (@orgId, NULL, '+1 555 010 0099', 'Missed', 0, NULL, (now() AT TIME ZONE 'utc') - interval '8 hours');

            INSERT INTO KnowledgeBase (OrganizationId, Category, Title, Content, SortOrder) VALUES
            (@orgId, 'BusinessInfo', 'About us', 'Demo Clinic is a family medical clinic in Springfield offering consultations, cardiology and dental care.', 1),
            (@orgId, 'FAQ', 'Do you accept walk-ins?', 'We recommend booking an appointment, but walk-ins are accepted based on availability.', 2),
            (@orgId, 'Policy', 'Cancellation policy', 'Appointments can be cancelled or rescheduled free of charge up to 12 hours in advance.', 3),
            (@orgId, 'EmergencyRule', 'Emergencies', 'For medical emergencies, always advise the caller to hang up and dial 911.', 4);

            INSERT INTO AgentConfig (OrganizationId, Voice, Language, Greeting, TransferNumber, Enabled, EnabledToolsJson) VALUES
            (@orgId, 'aura-athena', 'en-US',
             'Hi, thanks for calling Demo Clinic — you''re through to our AI assistant. How can I help?',
             '+1 555 010 0199', true, '[""book_appointment"",""cancel_appointment"",""reschedule_appointment"",""quote_price"",""transfer_call""]');",
            new { orgId, c1 = ids.C1, c2 = ids.C2, s1 = ids.S1, s2 = ids.S2, staff = ids.Staff });

        SeedDemoPlan(db, orgId);
        SeedHistory(db, orgId, ids);

        // The demo history is a year of calls, and the subscription above starts today. Left
        // unmarked they would all count as unbilled, so the dashboard would show a year of talk
        // time as "this period" and the first period close would bill the lot as overage. They are
        // stamped as already accounted for, which is what they are: history, not a debt.
        db.Execute(@"
            UPDATE CallLogs cl SET BilledPeriodEnd = s.CurrentPeriodStart
            FROM OrganizationSubscriptions s
            WHERE s.OrganizationId = cl.OrganizationId
              AND cl.OrganizationId = @orgId
              AND cl.BilledPeriodEnd IS NULL
              AND cl.StartedAt < s.CurrentPeriodStart;",
            new { orgId });
    }

    /// <summary>The demo rows the seed statements point at: the first two customers, two services and
    /// the first user (the demo's admin).</summary>
    private static (int C1, int C2, int S1, int S2, int Staff) DemoIds(NpgsqlConnection db, int orgId) =>
        db.QuerySingle<(int, int, int, int, int)>(@"
            SELECT (SELECT Id FROM Customers WHERE OrganizationId = @orgId ORDER BY Id LIMIT 1),
                   (SELECT Id FROM Customers WHERE OrganizationId = @orgId AND Name = 'Emma Wilson' ORDER BY Id LIMIT 1),
                   (SELECT Id FROM Services WHERE OrganizationId = @orgId ORDER BY Id LIMIT 1),
                   (SELECT Id FROM Services WHERE OrganizationId = @orgId AND Name = 'Cardiology Check' ORDER BY Id LIMIT 1),
                   (SELECT Id FROM Users WHERE OrganizationId = @orgId ORDER BY Id LIMIT 1)",
            new { orgId });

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
    private static void SeedDemoPlan(NpgsqlConnection db, int orgId)
    {
        db.Execute(@"
            INSERT INTO PricingPlans
                (Name, Description, Currency, Amount, BillingCycle, IncludedMinutes,
                 OverageRatePerMinute, SortOrder, IsActive)
            SELECT 'Starter', 'Demo tier — 500 AI minutes a month.', 'USD', 49.00, 'Monthly',
                   500, 0.1200, 1, true
            WHERE NOT EXISTS (SELECT 1 FROM PricingPlans WHERE Name = 'Starter');

            INSERT INTO OrganizationSubscriptions
                (OrganizationId, PlanId, PlanName, BillingCycle, Amount, Currency, StartedAt,
                 CurrentPeriodStart, CurrentPeriodEnd, IncludedMinutes, OverageRatePerMinute)
            SELECT @orgId, p.Id, p.Name, p.BillingCycle, p.Amount, p.Currency, now() AT TIME ZONE 'utc',
                   now() AT TIME ZONE 'utc', (now() AT TIME ZONE 'utc') + interval '1 month', p.IncludedMinutes,
                   p.OverageRatePerMinute
            FROM (SELECT * FROM PricingPlans WHERE Name = 'Starter' ORDER BY Id LIMIT 1) p
            ON CONFLICT (OrganizationId) DO NOTHING;",
            new { orgId });
    }

    /// <summary>
    /// Back-fills calls and completed appointments from the start of the year to today, so the
    /// dashboard's trends, talk-time balance and revenue chart have something to draw on a fresh
    /// install. Demo data only — it runs once, in the same block that creates the demo organization.
    ///
    /// Day number i counts from 0 on 1 January and drives the same arithmetic the original loop
    /// used, so the history has the same shape: Sundays closed, Saturdays quiet, weekdays busy, and
    /// a paid appointment every Tuesday and Thursday.
    /// </summary>
    private static void SeedHistory(NpgsqlConnection db, int orgId, (int C1, int C2, int S1, int S2, int Staff) ids)
    {
        db.Execute(@"
            WITH days AS (
                SELECT d::date AS day,
                       (row_number() OVER (ORDER BY d) - 1)::int AS i,
                       EXTRACT(DOW FROM d)::int AS dow           -- 0 = Sunday ... 6 = Saturday
                FROM generate_series(date_trunc('year', now() AT TIME ZONE 'utc'),
                                     date_trunc('day', now() AT TIME ZONE 'utc'),
                                     interval '1 day') AS d
            ),
            calls AS (
                -- Calls land between 09:00 and 17:00, clustered late morning.
                SELECT day, 9 + ((i * 3 + n * 2) % 8) AS hour, (i * 7 + n * 13) % 10 AS roll
                FROM days,
                     generate_series(0, CASE WHEN dow = 0 THEN 0 WHEN dow = 6 THEN 2 ELSE 4 + (i % 5) END - 1) AS n
            ),
            labelled AS (
                SELECT day, hour, roll,
                       CASE WHEN roll < 7 THEN 'Completed' WHEN roll < 9 THEN 'Transferred' ELSE 'Missed' END AS status
                FROM calls
            )
            INSERT INTO CallLogs (OrganizationId, CustomerId, FromNumber, Status, DurationSeconds, Summary, StartedAt)
            SELECT @orgId,
                   CASE WHEN roll % 3 = 0 THEN @c1::int WHEN roll % 3 = 1 THEN @c2::int END,
                   '+1 555 010 0' || right('000' || (100 + roll)::text, 3),
                   status,
                   CASE WHEN status = 'Missed' THEN 0 ELSE 90 + (roll * 37) % 260 END,
                   CASE WHEN status = 'Missed' THEN NULL ELSE 'Caller enquiry handled by the AI receptionist.' END,
                   day + make_interval(hours => hour)
            FROM labelled
            ORDER BY day, hour;

            -- A couple of completed, paid appointments a week keeps the revenue chart honest.
            WITH days AS (
                SELECT d::date AS day,
                       (row_number() OVER (ORDER BY d) - 1)::int AS i,
                       EXTRACT(DOW FROM d)::int AS dow
                FROM generate_series(date_trunc('year', now() AT TIME ZONE 'utc'),
                                     date_trunc('day', now() AT TIME ZONE 'utc'),
                                     interval '1 day') AS d
            )
            INSERT INTO Appointments (OrganizationId, CustomerId, ServiceId, StaffUserId, StartAt, EndAt,
                                      Status, PaymentStatus, Amount, CreatedAt)
            SELECT @orgId,
                   CASE WHEN i % 2 = 0 THEN @c1::int ELSE @c2::int END,
                   CASE WHEN i % 2 = 0 THEN @s2::int ELSE @s1::int END,
                   @staff,
                   day + interval '10 hours', day + interval '11 hours',
                   'Completed', 'Paid', 60 + (i % 6) * 25, day - interval '2 days'
            FROM days
            WHERE dow IN (2, 4)                                   -- Tuesday and Thursday
              AND day < (now() AT TIME ZONE 'utc')::date
            ORDER BY day;",
            new { orgId, c1 = ids.C1, c2 = ids.C2, s1 = ids.S1, s2 = ids.S2, staff = ids.Staff }, commandTimeout: 120);

        // Two closures ahead of today so the dashboard's holiday card has something to warn about.
        db.Execute(@"
            INSERT INTO Holidays (OrganizationId, Date, Name) VALUES
            (@orgId, (now() AT TIME ZONE 'utc')::date + 9, 'Staff training day'),
            (@orgId, (now() AT TIME ZONE 'utc')::date + 34, 'Public holiday — clinic closed');",
            new { orgId });
    }
}
