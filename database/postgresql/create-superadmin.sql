-- Create (or reset) a SuperAdmin account for the Frontly super admin console
-- (AiReceptionist.SuperAdmin):  superadmin@demo.com  with password  Super123!
--
-- The console signs in against the same Users table as the main app, but only accepts rows
-- whose Role = 'SuperAdmin' (PlatformAuthRepository.FindSuperAdminByEmailAsync). A tenant
-- login cannot open the console. The password is stored only as the bcrypt hash below, which
-- the console checks with BCrypt.Verify.
--
-- Note: the main API already seeds this exact account on first start (DbInitializer), so if the
-- app has run against FrontlyDB you can likely sign in already. This script is for when that
-- seed did not run, or to force the password back to Super123!. It is idempotent.
--
-- Console MFA: a second code is required only if ConsoleMfa:TotpSecret is set in the console's
-- settings. It is a single shared secret, not per-user, so this account needs no MFA setup of
-- its own — if you haven't configured that secret, email + password is all the console asks for.
--
-- Run it against FrontlyDB (not the postgres maintenance database), e.g. in pgAdmin's query tool
-- with FrontlyDB selected, or:  psql -d FrontlyDB -f create-superadmin.sql

DO $$
DECLARE
    v_org  integer;
    v_hash text := '$2a$11$JOjVL0fztsRBUU0uaZTDeuF4ayIxVrGcpyL3Y2O0Q9mSfK5pUQbXy';
BEGIN
    -- Every user (SuperAdmin included) belongs to an organization. Prefer the demo clinic, else
    -- the first org; if the database has none yet, create the demo one.
    SELECT id INTO v_org
    FROM   organizations
    WHERE  NOT isdeleted
    ORDER  BY (lower(name) = 'demo clinic') DESC, id
    LIMIT  1;

    IF v_org IS NULL THEN
        INSERT INTO organizations (name, industry, email, timezone)
        VALUES ('Demo Clinic', 'Medical Clinic', 'hello@democlinic.com', 'America/New_York')
        RETURNING id INTO v_org;
    END IF;

    IF EXISTS (SELECT 1 FROM users WHERE lower(email) = 'superadmin@demo.com' AND NOT isdeleted) THEN
        UPDATE users
        SET    passwordhash = v_hash,
               role         = 'SuperAdmin',
               emailverified = true
        WHERE  lower(email) = 'superadmin@demo.com' AND NOT isdeleted;
        RAISE NOTICE 'Reset existing superadmin@demo.com (password set to Super123!).';
    ELSE
        INSERT INTO users (organizationid, fullname, email, passwordhash, role, emailverified)
        VALUES (v_org, 'Platform Admin', 'superadmin@demo.com', v_hash, 'SuperAdmin', true);
        RAISE NOTICE 'Created superadmin@demo.com in organization %.', v_org;
    END IF;
END $$;
