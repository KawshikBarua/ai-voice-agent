-- Create (or reset) the admin account  admin@demo.com  with password  Admin123!
--
-- Role OrgAdmin — full access to one organization's dashboard.
-- The password is stored only as the bcrypt hash below; the app checks it with BCrypt.Verify,
-- exactly as it hashes the demo seed, so this logs in with no code change.
--
-- Note: when the app first starts against an empty database it already seeds this same
-- account (see DbInitializer.Seed). This script is for the case where that seed did not run,
-- or you want to force the password back to Admin123!. It is idempotent — safe to run again.
--
-- Run it against FrontlyDB (not the postgres maintenance database), e.g. in pgAdmin's query
-- tool with FrontlyDB selected, or:  psql -d FrontlyDB -f create-admin.sql

DO $$
DECLARE
    v_org  integer;
    v_hash text := '$2a$11$ltVCrGi5vNX1NH50bYf.sO1JuREjqL5h3w/QKHnZcP2e3Cgu6M2N6';
BEGIN
    -- The admin has to belong to an organization. Prefer the demo clinic, else the first org,
    -- and if the database has no organization yet, create the demo one.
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

    IF EXISTS (SELECT 1 FROM users WHERE lower(email) = 'admin@demo.com' AND NOT isdeleted) THEN
        UPDATE users
        SET    passwordhash = v_hash,
               role         = 'OrgAdmin',
               emailverified = true
        WHERE  lower(email) = 'admin@demo.com' AND NOT isdeleted;
        RAISE NOTICE 'Reset existing admin@demo.com (password set to Admin123!).';
    ELSE
        INSERT INTO users (organizationid, fullname, email, passwordhash, role, emailverified)
        VALUES (v_org, 'Victoria Adams', 'admin@demo.com', v_hash, 'OrgAdmin', true);
        RAISE NOTICE 'Created admin@demo.com in organization %.', v_org;
    END IF;
END $$;
