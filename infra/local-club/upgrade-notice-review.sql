-- upgrade.sql verifies the format and the installation before this block.
-- Only the stopped private copy receives the new, initially empty review module.
DO $source$
BEGIN
    IF to_regrole('club_notice_review') IS NOT NULL OR to_regclass('club.notice_policy') IS NOT NULL
       OR to_regclass('club.notice_repeat') IS NOT NULL OR to_regclass('club.d2_account') IS NULL
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND left(proname,7)='notice_')
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_directory','club_tariff_guard','club_channels')
              AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)<>3
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_directory','club_tariff_guard','club_channels'))
       OR (SELECT count(*) FROM pg_class c WHERE c.relnamespace='club'::regnamespace
              AND c.relname IN ('outbox','inbox','access','staff_assignment')
              AND c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity)<>4
       OR (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include binding-variants.sql
           ) AS known(fn,owner_name,body,compact) ON p.proname=known.fn
           WHERE p.pronamespace='club'::regnamespace AND p.proowner=known.owner_name::regrole
             AND p.prosecdef AND p.provolatile='v' AND NOT p.proisstrict AND NOT p.proleakproof
             AND p.oid IN (to_regprocedure('club.d2_binding()'),to_regprocedure('club.staff_session_ok(boolean)'),
                           to_regprocedure('club.delivery_version(int,int,text)'))
             AND has_function_privilege((CASE WHEN known.fn='delivery_version' THEN 'club_channels' ELSE 'club_runtime' END)::name,
                                        p.oid,'EXECUTE')
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                 IN (known.body,known.compact)
             AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                             AND q.proname=p.proname AND q.oid<>p.oid))<>3
    THEN RAISE EXCEPTION 'Expected earlier D2 inbox'; END IF;

    IF NOT has_table_privilege('club_runtime','club.inbox','SELECT')
       OR NOT has_table_privilege('club_dispatch','club.inbox','INSERT')
       OR has_any_column_privilege('club_dispatch','club.inbox','SELECT,UPDATE')
       OR has_any_column_privilege('club_runtime','club.outbox','SELECT,INSERT,UPDATE')
       OR has_any_column_privilege('club_runtime','club.inbox','INSERT,UPDATE')
       OR has_table_privilege('club_runtime','club.inbox','DELETE,TRUNCATE')
       OR has_table_privilege('club_runtime','club.outbox','DELETE,TRUNCATE')
       OR has_table_privilege('club_dispatch','club.inbox','DELETE,TRUNCATE')
       OR has_table_privilege('club_dispatch','club.outbox','DELETE,TRUNCATE')
    THEN RAISE EXCEPTION 'Expected earlier D2 inbox'; END IF;
END $source$;

-- include notice-review.sql

DO $check_notice$
BEGIN
    IF EXISTS (SELECT FROM club.notice_policy) OR EXISTS (SELECT FROM club.notice_repeat)
       OR (SELECT count(*) FROM pg_class c
           WHERE c.relnamespace='club'::regnamespace AND c.relname IN ('notice_policy','notice_repeat')
             AND c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity
             AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT,INSERT,UPDATE')
             AND NOT has_any_column_privilege('club_dispatch',c.oid,'SELECT,INSERT,UPDATE')
             AND NOT has_table_privilege('club_runtime',c.oid,'DELETE,TRUNCATE')
             AND NOT has_table_privilege('club_dispatch',c.oid,'DELETE,TRUNCATE'))<>2
       OR has_any_column_privilege('club_notice_review','club.outbox','INSERT,UPDATE')
       OR has_table_privilege('club_notice_review','club.outbox','DELETE,TRUNCATE')
       OR has_function_privilege('club_runtime','club.notice_recipient(int,int,text)','EXECUTE')
       OR has_function_privilege('club_dispatch','club.notice_retry(int,int,int,text)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.notice_retry(int,int,int,text)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.notice_cases(int,int,int,text,text)','EXECUTE')
    THEN RAISE EXCEPTION 'Unexpected D2 notice installation'; END IF;
END $check_notice$;
