-- upgrade.sql already verified this stopped copy and installation identity.
DO $source$
DECLARE
    rules int;
    copied boolean;
BEGIN
-- include report-source.sql
-- include cash-source.sql
-- include cash-ledger-source.sql

    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='owner_dispute_page')
       OR (NOT @page_only@ AND EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
               AND proname IN ('last_dispute','owner_decision_review')))
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_history_reader','club_tariff_guard')
           AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)<>2
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_history_reader','club_tariff_guard'))
       OR (SELECT count(*) FROM pg_class c
           WHERE c.relnamespace='club'::regnamespace AND c.relname IN ('dispute_policy','dispute_decision')
             AND c.relowner=current_user::regrole AND c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity
             AND has_any_column_privilege('club_runtime',c.oid,'INSERT')
             AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT,UPDATE')
             AND NOT has_table_privilege('club_runtime',c.oid,'DELETE,TRUNCATE')
             AND NOT has_any_column_privilege('club_reports',c.oid,'SELECT,INSERT,UPDATE')
             AND has_any_column_privilege('club_history_reader',c.oid,'SELECT')
             AND NOT has_any_column_privilege('club_history_reader',c.oid,'INSERT,UPDATE')
             AND NOT has_table_privilege('club_history_reader',c.oid,'DELETE,TRUNCATE'))<>2
       OR NOT EXISTS (SELECT FROM pg_policy p WHERE p.polrelid=to_regclass('club.dispute_decision')
           AND p.polname='dispute_read' AND p.polcmd='r' AND p.polpermissive
           AND p.polroles=ARRAY['club_history_reader'::regrole::oid])
       OR (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include binding-variants.sql
           ) AS known(fn,owner_name,body,compact) ON p.proname=known.fn
           WHERE p.pronamespace='club'::regnamespace AND p.proowner=known.owner_name::regrole
             AND p.prosecdef AND p.provolatile='v' AND NOT p.proisstrict AND NOT p.proleakproof
             AND p.oid IN (to_regprocedure('club.d2_binding()'),to_regprocedure('club.staff_session_ok(boolean)'),
                           to_regprocedure('club.dispute_rights(int,int)'))
             AND has_function_privilege('club_runtime',p.oid,'EXECUTE')
             AND has_function_privilege('club_history_reader',p.oid,'EXECUTE')
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                 IN (known.body,known.compact)
             AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                             AND q.proname=p.proname AND q.oid<>p.oid))<>3
       OR (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include decision-variants.sql
           ) AS known(is_copy,fn,body,compact) ON p.proname=known.fn AND known.is_copy=copied
           WHERE p.pronamespace='club'::regnamespace AND p.prokind='f' AND p.prosecdef
             AND p.proowner=CASE WHEN p.proname='dispute_evidence' THEN 'club_payments'::regrole
                                 ELSE 'club_reports'::regrole END
             AND p.oid IN (to_regprocedure('club.dispute_evidence(int,int,text,uuid,uuid)'),
                           to_regprocedure('club.dispute_snapshot(int,int,timestamptz,bigint,bigint)'),
                           to_regprocedure('club.owner_cash_review(int,int,timestamptz,timestamptz)'))
             AND p.provolatile=CASE WHEN p.proname='dispute_snapshot' THEN 'v' ELSE 's' END::"char"
             AND NOT p.proleakproof AND NOT p.proisstrict AND p.pronargdefaults=0
             AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
             AND has_function_privilege('club_reports',p.oid,'EXECUTE')
             AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=(p.proname<>'dispute_evidence')
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                 IN (known.body,known.compact)
             AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                             AND q.proname=p.proname AND q.oid<>p.oid))<>3
       OR NOT has_function_privilege('club_reports',to_regprocedure('club.dispute_rights(int,int)'),'EXECUTE')
    THEN RAISE EXCEPTION 'Expected prior owner decision source'; END IF;

    IF @page_only@ AND (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include summary-variants.sql
          ) AS known(is_copy,fn,body,compact) ON p.proname=known.fn AND known.is_copy=copied
          WHERE p.pronamespace='club'::regnamespace AND p.prosecdef AND p.prokind='f'
            AND p.oid IN (to_regprocedure('club.last_dispute(int,int,bigint,bigint)'),
                          to_regprocedure('club.owner_decision_review(int,int,timestamptz,timestamptz)'))
            AND p.proowner=CASE WHEN p.proname='last_dispute' THEN 'club_history_reader'::regrole
                                ELSE 'club_reports'::regrole END
            AND p.provolatile=CASE WHEN p.proname='last_dispute' THEN 's' ELSE 'v' END::"char"
            AND NOT p.proleakproof AND NOT p.proisstrict AND p.pronargdefaults=0
            AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
            AND has_function_privilege('club_reports',p.oid,'EXECUTE')
            AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=(p.proname<>'last_dispute')
            AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                IN (known.body,known.compact)
            AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                            AND q.proname=p.proname AND q.oid<>p.oid))<>2
    THEN RAISE EXCEPTION 'Expected prior owner decision source'; END IF;

    EXECUTE replace($decisions$
-- include owner-decisions.sql
$decisions$,'_review_rows(',CASE WHEN copied THEN '_issue_rows(' ELSE '_review_rows(' END);
    IF has_function_privilege('club_runtime','club.last_dispute(int,int,bigint,bigint)','EXECUTE')
       OR NOT has_function_privilege('club_reports','club.last_dispute(int,int,bigint,bigint)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.owner_decision_review(int,int,timestamptz,timestamptz)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.owner_dispute_page(int,int,int,timestamptz,timestamptz,timestamptz,bigint,bigint,text)','EXECUTE')
    THEN RAISE EXCEPTION 'Unexpected owner decision installation'; END IF;
END $source$;
