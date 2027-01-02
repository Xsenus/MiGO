-- upgrade.sql verifies the installation. Only install packaged, read-only functions.
DO $source$
DECLARE
    rules int;
    copied boolean;
BEGIN
-- include report-source.sql
-- include cash-source.sql
-- include cash-ledger-source.sql

    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
               AND proname IN ('order_refunds','finance_refunds'))
       OR to_regclass('club.d2_account') IS NULL
       OR (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include binding-variants.sql
           ) AS known(fn,owner_name,body,compact) ON p.proname=known.fn
           WHERE p.pronamespace='club'::regnamespace AND p.proowner=known.owner_name::regrole
             AND p.prokind='f' AND NOT p.proisstrict AND NOT p.proleakproof AND p.pronargdefaults=0
             AND ((p.oid IN (to_regprocedure('club.d2_binding()'),to_regprocedure('club.staff_session_ok(boolean)'))
                   AND p.prosecdef AND p.provolatile='v' AND has_function_privilege('club_runtime',p.oid,'EXECUTE'))
               OR (p.oid=to_regprocedure('club.refund_ledger_ok(int,int,uuid,uuid)')
                   AND NOT p.prosecdef AND p.provolatile='s' AND p.prorettype='boolean'::regtype
                   AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
                   AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                   AND p.proacl::text='{club_payments=X/club_payments}'))
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                 IN (known.body,known.compact)
             AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                             AND q.proname=p.proname AND q.oid<>p.oid))<>3
    THEN RAISE EXCEPTION 'Expected earlier refund report source'; END IF;

    EXECUTE replace($details$
-- include refund-report.sql
$details$,'_review_rows(',CASE WHEN copied THEN '_issue_rows(' ELSE '_review_rows(' END);
END $source$;

DO $check_refunds$
BEGIN
    IF has_function_privilege('club_runtime','club.order_refunds(int,int,text,uuid,uuid)','EXECUTE')
       OR NOT has_function_privilege('club_reports','club.order_refunds(int,int,text,uuid,uuid)','EXECUTE')
       OR NOT has_function_privilege('club_runtime','club.finance_refunds(int,int,timestamptz,bigint,bigint)','EXECUTE')
       OR has_any_column_privilege('club_runtime','club.refund_part','SELECT')
       OR has_any_column_privilege('club_runtime','club.refund_event','SELECT')
    THEN RAISE EXCEPTION 'Unexpected refund report installation'; END IF;
END $check_refunds$;
