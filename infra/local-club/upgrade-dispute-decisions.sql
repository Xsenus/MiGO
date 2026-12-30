-- upgrade.sql has already checked the stopped copy and installation identity.
-- Reuse the recognized finance projections. Never derive SQL from stored function bodies.
DO $source$
DECLARE
    rules int;
    copied boolean;
BEGIN
-- include report-source.sql
-- include cash-source.sql
-- include cash-ledger-source.sql

    IF to_regclass('club.dispute_policy') IS NOT NULL OR to_regclass('club.dispute_decision') IS NOT NULL
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
                  AND proname IN ('last_dispute','owner_decision_review','owner_dispute_page'))
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND left(proname,8)='dispute_')
       OR to_regclass('club.history_policy') IS NULL OR to_regclass('club.d2_account') IS NULL
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_history_reader','club_tariff_guard')
           AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)<>2
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_history_reader','club_tariff_guard'))
       OR (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include binding-variants.sql
           ) AS known(fn,owner_name,body,compact) ON p.proname=known.fn
           WHERE p.pronamespace='club'::regnamespace AND p.proowner=known.owner_name::regrole
             AND p.prosecdef AND p.provolatile='v' AND NOT p.proisstrict AND NOT p.proleakproof
             AND p.oid IN (to_regprocedure('club.d2_binding()'),to_regprocedure('club.staff_session_ok(boolean)'),
                           to_regprocedure('club.history_options(int,int)'))
             AND has_function_privilege('club_runtime',p.oid,'EXECUTE')
             AND has_function_privilege('club_history_reader',p.oid,'EXECUTE')
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                 IN (known.body,known.compact)
             AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                             AND q.proname=p.proname AND q.oid<>p.oid))<>3
    THEN RAISE EXCEPTION 'Expected earlier D2 dispute source'; END IF;

    EXECUTE replace($decisions$
-- include dispute-decisions.sql
$decisions$,'_review_rows(',CASE WHEN copied THEN '_issue_rows(' ELSE '_review_rows(' END);
END $source$;

DO $check_disputes$
BEGIN
    IF EXISTS (SELECT FROM club.dispute_policy) OR EXISTS (SELECT FROM club.dispute_decision)
       OR (SELECT count(*) FROM pg_class c
           WHERE c.relnamespace='club'::regnamespace AND c.relname IN ('dispute_policy','dispute_decision')
             AND c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity
             AND has_any_column_privilege('club_runtime',c.oid,'INSERT')
             AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT,UPDATE')
             AND NOT has_table_privilege('club_runtime',c.oid,'DELETE,TRUNCATE'))<>2
       OR has_function_privilege('club_runtime','club.dispute_evidence(int,int,text,uuid,uuid)','EXECUTE')
       OR has_function_privilege('club_runtime','club.last_dispute(int,int,bigint,bigint)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.owner_decision_review(int,int,timestamptz,timestamptz)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.dispute_rights(int,int)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.dispute_snapshot(int,int,timestamptz,bigint,bigint)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.dispute_log(int,int,bigint,bigint,bigint)','EXECUTE')
    THEN RAISE EXCEPTION 'Unexpected dispute installation'; END IF;
END $check_disputes$;
