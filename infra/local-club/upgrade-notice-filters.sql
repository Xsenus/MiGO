-- Add one reader to a stopped D2 copy with the original review journal.
DO $source$
BEGIN
    IF to_regrole('club_notice_review') IS NULL OR to_regclass('club.d2_account') IS NULL
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='notice_page')
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_notice_review','club_directory','club_tariff_guard')
            AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)<>3
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_notice_review','club_directory','club_tariff_guard'))
       OR (SELECT count(*) FROM pg_class c WHERE c.relnamespace='club'::regnamespace
              AND c.relname IN ('outbox','inbox','access','staff_assignment','notice_policy','notice_repeat')
              AND c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity)<>6
    THEN RAISE EXCEPTION 'Expected earlier D2 review'; END IF;

    IF (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include binding-variants.sql
           ) AS known(fn,owner_name,body,compact) ON p.proname=known.fn
           WHERE p.pronamespace='club'::regnamespace AND p.proowner=known.owner_name::regrole
             AND p.prosecdef=(p.proname<>'notice_recipient') AND p.provolatile='v'
             AND NOT p.proisstrict AND NOT p.proleakproof
             AND p.oid IN (to_regprocedure('club.d2_binding()'),to_regprocedure('club.staff_session_ok(boolean)'),
                           to_regprocedure('club.delivery_version(int,int,text)'),to_regprocedure('club.notice_rights(int,int)'),
                           to_regprocedure('club.notice_recipient(int,int,text)'),to_regprocedure('club.notice_cases(int,int,int,text,text)'),
                           to_regprocedure('club.notice_retry(int,int,int,text)'))
             AND has_function_privilege('club_notice_review',p.oid,'EXECUTE')
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                 IN (known.body,known.compact)
             AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                             AND q.proname=p.proname AND q.oid<>p.oid))<>7
       OR NOT has_function_privilege('club_runtime','club.notice_cases(int,int,int,text,text)','EXECUTE')
       OR has_function_privilege('club_dispatch','club.notice_cases(int,int,int,text,text)','EXECUTE')
       OR has_function_privilege('club_runtime','club.notice_recipient(int,int,text)','EXECUTE')
       OR has_any_column_privilege('club_runtime','club.outbox','SELECT,INSERT,UPDATE')
       OR has_any_column_privilege('club_runtime','club.inbox','INSERT,UPDATE')
       OR has_any_column_privilege('club_notice_review','club.outbox','INSERT,UPDATE')
       OR EXISTS (SELECT FROM pg_class c WHERE c.relnamespace='club'::regnamespace
           AND c.relname IN ('notice_policy','notice_repeat') AND
           (has_any_column_privilege('club_runtime',c.oid,'SELECT,INSERT,UPDATE')
             OR has_any_column_privilege('club_dispatch',c.oid,'SELECT,INSERT,UPDATE')
             OR has_table_privilege('club_runtime',c.oid,'DELETE,TRUNCATE')
             OR has_table_privilege('club_dispatch',c.oid,'DELETE,TRUNCATE')))
    THEN RAISE EXCEPTION 'Expected earlier D2 review'; END IF;
END $source$;

-- include notice-page.sql

DO $finish_page$
BEGIN
    IF NOT has_function_privilege('club_runtime','club.notice_page(int,int,int,text,text)','EXECUTE')
       OR has_function_privilege('club_dispatch','club.notice_page(int,int,int,text,text)','EXECUTE')
    THEN RAISE EXCEPTION 'Unexpected D2 notice reader'; END IF;
END $finish_page$;
