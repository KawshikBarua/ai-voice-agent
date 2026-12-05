-- Request log for AiDB: every call to the tenant API with its request and response, secrets masked.
--
-- Both server applications run these statements automatically at startup, idempotently, from the
-- shared source file backend/Shared/RequestLogSchema.cs. This script is the readable mirror of that
-- file — keep the two in step. Safe to re-run.
USE AiDB;
GO

IF OBJECT_ID('ApiRequestLogs') IS NULL
CREATE TABLE ApiRequestLogs (
    Id BIGINT IDENTITY PRIMARY KEY,
    OccurredAt DATETIME2 NOT NULL,
    Source NVARCHAR(20) NOT NULL,            -- WebApp | VoiceAgent | SuperAdmin | LiveKit | Stripe
    OrganizationId INT NULL,                 -- no foreign keys: the log accepts any request
    UserId INT NULL,
    CallId NVARCHAR(100) NULL,               -- voice platform call id, groups one call's tool requests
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
    TraceId NVARCHAR(64) NOT NULL,
    Error NVARCHAR(1000) NULL
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ApiRequestLogs_OccurredAt')
CREATE INDEX IX_ApiRequestLogs_OccurredAt ON ApiRequestLogs (OccurredAt);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ApiRequestLogs_Org_Id')
CREATE INDEX IX_ApiRequestLogs_Org_Id ON ApiRequestLogs (OrganizationId, Id DESC) WHERE OrganizationId IS NOT NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ApiRequestLogs_CallId')
CREATE INDEX IX_ApiRequestLogs_CallId ON ApiRequestLogs (CallId) WHERE CallId IS NOT NULL;
GO
