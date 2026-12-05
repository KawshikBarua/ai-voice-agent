namespace AiReceptionist.Shared;

/// <summary>
/// The request log: one row per call to the tenant API, holding what came in and what went out, with
/// secrets masked before the row is written (see <c>LogRedactor</c> in the API).
///
/// Shared by both server applications, like <see cref="BillingSchema"/>: the API writes the rows and the
/// super admin console reads them, so whichever starts first creates the table.
///
/// There are no foreign keys on purpose. The log has to accept a row for any request, including one
/// that names an organization or user that does not exist, and an insert must never fail or wait
/// because of a lock on a business table.
///
/// Mirrors <c>database/postgresql/01_schema.sql</c>; keep both in step.
/// </summary>
public static class RequestLogSchema
{
    /// <summary>Each statement runs as its own batch.</summary>
    public static readonly string[] Statements =
    [
        """
        IF OBJECT_ID('ApiRequestLogs') IS NULL
        CREATE TABLE ApiRequestLogs (
            Id BIGINT IDENTITY PRIMARY KEY,
            OccurredAt DATETIME2 NOT NULL,
            -- WebApp | VoiceAgent | SuperAdmin | LiveKit | Stripe
            Source NVARCHAR(20) NOT NULL,
            OrganizationId INT NULL,
            UserId INT NULL,
            -- The voice platform's id for the phone call, so one call's tool requests can be read together.
            CallId NVARCHAR(100) NULL,
            Method NVARCHAR(10) NOT NULL,
            Path NVARCHAR(500) NOT NULL,
            QueryString NVARCHAR(2000) NULL,
            StatusCode INT NOT NULL,
            DurationMs INT NOT NULL,
            RequestHeaders NVARCHAR(MAX) NULL,
            RequestBody NVARCHAR(MAX) NULL,
            RequestBytes BIGINT NULL,
            ResponseBody NVARCHAR(MAX) NULL,
            ResponseBytes BIGINT NULL,
            ClientIp NVARCHAR(64) NULL,
            UserAgent NVARCHAR(400) NULL,
            -- HttpContext.TraceIdentifier, which also appears in the application's own log lines.
            TraceId NVARCHAR(64) NOT NULL,
            Error NVARCHAR(1000) NULL
        );
        """,

        // Retention deletes by age; the console's date filter reads it too.
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ApiRequestLogs_OccurredAt')
        CREATE INDEX IX_ApiRequestLogs_OccurredAt ON ApiRequestLogs (OccurredAt);
        """,

        // The console lists one organization's requests newest first.
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ApiRequestLogs_Org_Id')
        CREATE INDEX IX_ApiRequestLogs_Org_Id ON ApiRequestLogs (OrganizationId, Id DESC)
        WHERE OrganizationId IS NOT NULL;
        """,

        // Every tool request the voice agent made during one phone call.
        """
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ApiRequestLogs_CallId')
        CREATE INDEX IX_ApiRequestLogs_CallId ON ApiRequestLogs (CallId)
        WHERE CallId IS NOT NULL;
        """,
    ];
}
