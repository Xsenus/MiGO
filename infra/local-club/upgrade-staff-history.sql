-- upgrade.sql verifies the installation, format and PostgreSQL version first.
-- Existing events and D2 assignments are the source of truth. No backfill.
DO $history$
BEGIN
    IF to_regclass('club.d2_account') IS NULL OR to_regprocedure('club.d2_binding()') IS NULL
       OR to_regclass('club.staff_event') IS NULL OR to_regclass('club.shift_event') IS NULL
       OR to_regrole('club_history_reader') IS NOT NULL OR to_regclass('club.history_policy') IS NOT NULL
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
                  AND proname IN ('staff_history','history_options'))
    THEN RAISE EXCEPTION 'Expected earlier LocalClub with D2 and staff events'; END IF;
    IF EXISTS (
        SELECT FROM pg_roles r CROSS JOIN (VALUES ('club.staff_event'),('club.shift_event')) e(name)
        WHERE r.rolcanlogin AND NOT r.rolsuper AND has_any_column_privilege(r.oid,e.name,'SELECT')
    ) THEN RAISE EXCEPTION 'Unexpected direct event reader'; END IF;
END $history$;

-- include staff-history.sql

DO $verify_history$
BEGIN
    IF EXISTS (SELECT FROM club.history_policy)
       OR has_any_column_privilege('club_runtime','club.history_policy','SELECT')
       OR NOT has_function_privilege('club_runtime','club.history_options(int,int)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.staff_history(int,int,text,text,int,int)','EXECUTE')
    THEN RAISE EXCEPTION 'Unexpected history configuration'; END IF;
END $verify_history$;
