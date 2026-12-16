-- Все пробы одного запуска идут через один backend и от имени невладеющей роли.
SET plpgsql.check_asserts = on;
DO $$
BEGIN
    ASSERT current_user = 'probe_app' AND session_user = current_user;
    ASSERT current_database() IN ('g0_probe', 'g0_restore');
    ASSERT row_security_active('probe_org');
    ASSERT NOT has_table_privilege('probe_org', 'INSERT');
    ASSERT row_security_active('probe_site') AND row_security_active('probe_claim');
    ASSERT NOT has_table_privilege('probe_claim', 'TRUNCATE');
    ASSERT NOT has_table_privilege('probe_site', 'TRUNCATE');
END $$;

CREATE FUNCTION pg_temp.no_context() RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    ASSERT nullif(current_setting('migo.org', true), '') IS NULL, 'stale context';
    ASSERT NOT EXISTS (SELECT FROM probe_org), 'organization leak';
    ASSERT NOT EXISTS (SELECT FROM probe_site), 'site leak';
    ASSERT NOT EXISTS (SELECT FROM probe_claim), 'claim leak';
    BEGIN
        INSERT INTO probe_site VALUES ('A', 99);
        RAISE EXCEPTION 'write without context';
    EXCEPTION WHEN insufficient_privilege THEN NULL;
    END;
END $$;

DO $$ BEGIN PERFORM pg_temp.no_context(); END $$;
BEGIN;
SET LOCAL migo.org = 'A';
DO $$
DECLARE
    invalid_slot tstzrange;
BEGIN
    ASSERT (SELECT count(*) = 1 AND bool_and(org = 'A') FROM probe_org);
    ASSERT (SELECT array_agg(site_no ORDER BY site_no) FROM probe_site) = ARRAY[1, 2];
    ASSERT (SELECT count(*) = 1 AND bool_and(org = 'A') FROM probe_claim);
    DELETE FROM probe_site WHERE org = 'B';
    ASSERT NOT FOUND, 'foreign row deleted';
    FOREACH invalid_slot IN ARRAY ARRAY[
        'empty'::tstzrange, '(,2030-01-03 10:00Z)', '[2030-01-03 09:00Z,)',
        '[2030-01-03 09:00Z,infinity)', '[-infinity,2030-01-03 10:00Z)',
        '(2030-01-03 09:00Z,2030-01-03 10:00Z)', '[2030-01-03 09:00Z,2030-01-03 10:00Z]'
    ] LOOP
        BEGIN
            INSERT INTO probe_claim VALUES ('A', 1, 8, invalid_slot);
            RAISE EXCEPTION 'invalid range accepted: %', invalid_slot;
        EXCEPTION WHEN check_violation THEN NULL;
        END;
    END LOOP;
    BEGIN
        UPDATE probe_site SET org = 'B' WHERE site_no = 2;
        RAISE EXCEPTION 'cross-organization update';
    EXCEPTION WHEN insufficient_privilege THEN NULL;
    END;
    BEGIN
        INSERT INTO probe_claim VALUES ('B', 1, 8, '[2030-01-03 09:00Z,2030-01-03 10:00Z)');
        RAISE EXCEPTION 'foreign claim';
    EXCEPTION WHEN insufficient_privilege THEN NULL;
    END;
    BEGIN
        INSERT INTO probe_claim VALUES ('A', 2, 7, '[2030-01-03 09:30Z,2030-01-03 10:30Z)');
        RAISE EXCEPTION 'overlap across branches';
    EXCEPTION WHEN exclusion_violation THEN NULL;
    END;
END $$;
COMMIT;
DO $$ BEGIN PERFORM pg_temp.no_context(); END $$;

BEGIN;
SET LOCAL migo.org = 'B';
DO $$
BEGIN
    ASSERT (SELECT count(*) = 1 AND bool_and(org = 'B' AND site_no = 1) FROM probe_site);
    ASSERT (SELECT count(*) = 1 AND bool_and(org = 'B') FROM probe_claim);
    BEGIN
        INSERT INTO probe_claim VALUES ('B', 2, 8, '[2030-01-03 09:00Z,2030-01-03 10:00Z)');
        RAISE EXCEPTION 'foreign site reference';
    EXCEPTION WHEN foreign_key_violation THEN NULL;
    END;
END $$;
INSERT INTO probe_claim VALUES ('B', 1, 7, '[2030-01-03 10:00Z,2030-01-03 11:00Z)');
ROLLBACK;
DO $$ BEGIN PERFORM pg_temp.no_context(); END $$;

BEGIN;
SAVEPOINT before_bind;
SET LOCAL migo.org = 'A';
ROLLBACK TO SAVEPOINT before_bind;
DO $$ BEGIN PERFORM pg_temp.no_context(); END $$;
SET LOCAL migo.org = 'B';
DO $$ BEGIN ASSERT (SELECT count(*) = 1 AND bool_and(org = 'B') FROM probe_claim); END $$;
COMMIT;
DO $$ BEGIN PERFORM pg_temp.no_context(); END $$;
BEGIN;
SET LOCAL migo.org = 'unknown';
DO $$
BEGIN
    ASSERT NOT EXISTS (SELECT FROM probe_org);
    ASSERT NOT EXISTS (SELECT FROM probe_site);
    ASSERT NOT EXISTS (SELECT FROM probe_claim);
END $$;
ROLLBACK;
SELECT current_database() AS checked_database, current_user AS verified_role;
