-- Apply only to a stopped D2 copy with the original decision ledger.
-- Neither past decisions nor evidence of payment is rewritten.
DO $source$
DECLARE
    rules int;
BEGIN
-- include report-source.sql

    IF to_regclass('club.d2_account') IS NULL OR to_regclass('club.dispute_policy') IS NULL
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_reports','club_payments')
           AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)<>2
       OR EXISTS (SELECT FROM pg_auth_members WHERE 'club_reports'::regrole IN (roleid,member)
                                                OR 'club_payments'::regrole IN (roleid,member))
       OR NOT EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('club.dispute_decision')
           AND c.relkind='r' AND c.relowner=current_user::regrole AND c.relrowsecurity AND c.relforcerowsecurity
           AND has_any_column_privilege('club_runtime',c.oid,'INSERT')
           AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT,UPDATE')
           AND NOT has_table_privilege('club_runtime',c.oid,'DELETE,TRUNCATE'))
       OR has_any_column_privilege('club_payments','club.receipt','SELECT,INSERT,UPDATE')
       OR EXISTS (SELECT FROM unnest(ARRAY['tenant','venue','entry_id','action','version']) field
                  WHERE NOT has_column_privilege('club_reports','club.receipt',field,'SELECT'))
       OR NOT has_function_privilege('club_reports','club.scoped(int,int)','EXECUTE')
       OR NOT has_function_privilege('club_reports','club.actor()','EXECUTE')
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='dispute_move_version')
       OR (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='dispute_evidence')<>1
       OR NOT EXISTS (SELECT FROM pg_proc p WHERE p.oid=to_regprocedure('club.dispute_evidence(int,int,text,uuid,uuid)')
           AND p.proowner='club_payments'::regrole AND p.prosecdef AND p.provolatile='s'
           AND p.prorettype='bytea'::regtype AND NOT p.proisstrict AND NOT p.proleakproof
           AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
           AND has_function_privilege('club_reports',p.oid,'EXECUTE')
           AND NOT has_function_privilege('club_runtime',p.oid,'EXECUTE')
           AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
               ='@prior_evidence@')
    THEN RAISE EXCEPTION 'Expected earlier dispute evidence'; END IF;
END $source$;

-- include move-evidence.sql

DO $finish$
BEGIN
    IF has_any_column_privilege('club_payments','club.receipt','SELECT,INSERT,UPDATE')
       OR has_function_privilege('club_runtime','club.dispute_move_version(int,int,uuid)','EXECUTE')
       OR has_function_privilege('club_runtime','club.dispute_evidence(int,int,text,uuid,uuid)','EXECUTE')
       OR NOT has_function_privilege('club_payments','club.dispute_move_version(int,int,uuid)','EXECUTE')
       OR NOT has_function_privilege('club_reports','club.dispute_evidence(int,int,text,uuid,uuid)','EXECUTE')
    THEN RAISE EXCEPTION 'Unexpected dispute evidence privileges'; END IF;
END $finish$;
