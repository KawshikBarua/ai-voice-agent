# Security tests and settings

## Tests

    dotnet run --project backend/AiReceptionist.SecurityTests
    node backend/AiReceptionist.SecurityTests/tenant-isolation.mjs http://localhost:5200

The first needs no database, except for one check (signing out in the middle of a token refresh) that
is skipped unless `SECURITY_TESTS_DB` holds a connection string to a database on this computer. It
works in a schema of its own there and drops it afterwards. The second needs the API running against a local or test database;
it registers two throwaway businesses there and refuses any host but localhost.

## Settings

Put secrets in `appsettings.Local.json` (git-ignored) or the host's settings.

| Setting | App | Default | What it does |
|---|---|---|---|
| `Secrets:EncryptionKey` | API | none | Encrypts the LiveKit secret in the database. Create with `-- secret-key`, back it up, then re-enter the secret in the console. |
| `ConsoleMfa:TotpSecret` | Console | none | Requires an authenticator code at sign-in. Create with `-- totp`. One secret shared by all operators. |
| `VoiceAgent:RequireCallerId` | API | true outside Development | Appointment details and changes only from the number on the booking. |
| `Auth:MaxFailedLogins` / `Auth:LockoutMinutes` | API | 20 / 15 | Per-account sign-in lockout. |
| `Limits:MaxRequestBodyBytes` | API | 1048576 | Largest request body. |
| `Encryption:MaxSessions` | API | 10000 | Cap on payload-encryption sessions. |
| `ForwardedHeaders:KnownProxies` | Both | none | Proxy IP addresses whose client-address headers are trusted. |
| `Https:Redirect` | API | false | Redirect HTTP to HTTPS in the app. |
| `Seed:TenantPassword` / `Seed:ScenarioPassword` | API | random | Password for accounts the seed commands create. |
