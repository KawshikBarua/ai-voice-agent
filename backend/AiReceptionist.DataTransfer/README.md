# SQL Server → PostgreSQL data transfer

A one-off copy of the old AiDB SQL Server database into the PostgreSQL schema. Run it once, during
the switch-over, from a machine that can reach both databases (normally your PC, with an SSH tunnel
to the server — see `deploy/vultr/README.md`, step 3a).

```powershell
dotnet run --project backend/AiReceptionist.DataTransfer -- `
  --from "Server=localhost\SQLEXPRESS;Database=AiDB;Trusted_Connection=True;TrustServerCertificate=True;" `
  --to   "Host=127.0.0.1;Port=5432;Database=frontly;Username=frontly;Password=..." `
  --dry-run
```

| Option | Meaning |
| --- | --- |
| `--from` | SQL Server connection string (the login needs read access to every table) |
| `--to` | PostgreSQL connection string. The database must exist; the schema is applied here |
| `--dry-run` | Copy and verify everything, then roll back. Run this first |
| `--overwrite` | Empty every PostgreSQL table first. Without it the target must be empty |

## What it does

1. Applies the schema (`backend/Shared/DatabaseSchema.cs`), exactly as the apps do at startup.
2. Matches tables and columns by name. PostgreSQL keeps the SQL Server names in lower case, so no
   mapping is needed. It lists what the new design leaves behind (the legacy Retell tables and
   columns, `Users.MfaEnabled`) and refuses to start if a required column would have no value.
3. Copies every table with binary `COPY`, parents before children, so every foreign key is checked
   as the rows arrive. `BIT` becomes `boolean`, `DATETIME2` is copied as stored (no time-zone shift),
   and NUL characters, which PostgreSQL text cannot hold, are dropped.
4. Moves every identity sequence past the highest copied id, so new rows never collide.
5. Compares the row count of every table on both sides.

All of steps 3–5 run in **one transaction**: if anything fails, nothing is written and the message
names the table, the row (`COPY ..., line N`) and the rule it broke.

## If it stops on a row

The PostgreSQL schema enforces rules SQL Server did not, so old data can fail them:

| Message mentions | Cause | Fix in SQL Server, then run again |
| --- | --- | --- |
| `ck_users_password_is_bcrypt` / `ck_passwordresets_hash_is_bcrypt` | A password stored in plain text | Reset that user's password in the app, or delete the reset row |
| `..._fkey` | A row points at a row that no longer exists (e.g. an appointment's employee) | Set the reference to NULL, or delete the orphan |
| `ux_users_email` | Two live accounts whose emails differ only in case | Soft-delete or rename one |
| `value too long for type character varying(n)` | Text longer than the new column | Shorten it |

Before the real run, stop the API, the console and the voice agent so nothing is written to SQL
Server while it is being read. Afterwards, point both apps at PostgreSQL and start them: they find
the schema already in place and do not seed demo data into a database that has organizations.
