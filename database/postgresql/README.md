# PostgreSQL migration: status

## Done
- `01_schema.sql`: 32 tables (including `apirequestlogs`, the request log), applied to an empty PostgreSQL 16 database.
  The apps apply the same script at startup from `backend/Shared/DatabaseSchema.cs`, generated from this file.
- `er-diagram.pdf`: generated from that database. Page 1 shows all 32 tables with every
  relationship (39 foreign keys, 14 unenforced references). The other pages show every column, one area per page.
  `er-diagram.png` is page 1.
- Code converted: Npgsql replaces SqlClient in both apps; every repository, seeder and initializer
  runs PostgreSQL SQL. Every statement is compiled against this schema by a checker (278 statements and
  dynamic variants, 0 errors), and every repository method has been run against a real database.
- Tested end to end on PostgreSQL 16: security tests, the two-tenant isolation test, a 132-call API
  smoke test, the console's pages, both seed commands, concurrent booking (10 callers, one slot: exactly
  the capacity booked) and concurrent Stripe webhook claims (exactly one winner).
- Data transfer from SQL Server: `backend/AiReceptionist.DataTransfer`.
- `deploy/vultr` installs and backs up PostgreSQL instead of SQL Server.

## Design
- Dropped: legacy Retell tables/columns, unread old prompt columns, `Users.MfaEnabled`
  (also removed from the `User` entity).
- Added foreign keys for employee, plan, appointment and organization references, plus missing indexes.
- Kept without foreign keys: audit log ids and "...ByUserId" columns.
- Unquoted names (stored lowercase), so table and column names in queries keep working.

## How the conversion was done
- Booleans are `true`/`false`; `IsDeleted = false` is matched by the `NOT isdeleted` partial indexes.
- `TOP` → `LIMIT`, `OUTPUT INSERTED` → `RETURNING`, `MERGE`/`IF @@ROWCOUNT` → `INSERT ... ON CONFLICT`,
  `DATEADD` → interval arithmetic, `ISNULL` → `COALESCE`, `IN @list` → `= ANY(@list)`.
- Locking hints: bookings take a per-organization advisory lock; the alert sweep uses
  `FOR UPDATE SKIP LOCKED`; the Stripe webhook claim is one statement.
- Email lookups: `lower(Email) = lower(@email)` (uses `ux_users_email`). Searches: `ILIKE`, with
  backslash as the LIKE escape character.
- `ORDER BY x DESC` puts NULLs first in PostgreSQL; `NULLS LAST` where the order is shown or paged.
- Timestamps are `timestamp` without time zone (`Npgsql.EnableLegacyTimestampBehavior`), and Dapper
  sends DateTime parameters as `timestamp` so a NULL date still has a type.

## Open design decisions
- User references such as `modifiedbyuserid`, `recordedbyuserid`, `acknowledgedbyuserid` and `timelineevents.userid`
  are not foreign keys (dashed in the diagram). Users are never hard-deleted, so FKs are safe to add.
  Keep `auditlogs` unconstrained.
- Tenant consistency: nothing stops an appointment in organization A pointing at a customer in organization B.
  Composite FKs on (organizationid, id) would enforce this in the database.

## Secrets
- User and temporary passwords are BCrypt hashes (one-way), enforced by a check constraint.
- `LiveKitConnection.ApiSecret` is encrypted by `SecretProtector` only when its key is configured.
