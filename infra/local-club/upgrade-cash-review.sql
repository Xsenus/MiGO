-- On a stopped copy only. Install one read projection over an existing,
-- validated receipt module. Preserve every observation and original function.
DO $source$
DECLARE
    rules int;
    copied boolean;
BEGIN
-- include report-source.sql
-- include cash-source.sql

    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='finance_cash_page')
       OR NOT EXISTS (SELECT FROM pg_class c JOIN pg_policy p ON p.polrelid=c.oid
          WHERE c.relnamespace='club'::regnamespace AND c.relname='cash_event' AND c.relkind='r'
            AND c.relowner=current_user::regrole AND c.relrowsecurity AND c.relforcerowsecurity
            AND p.polname='scoped_cash' AND p.polpermissive AND p.polcmd='*'
            AND p.polroles=ARRAY['club_payments'::regrole::oid]
            AND pg_get_expr(p.polqual,c.oid)='club.scoped(tenant, venue)'
            AND pg_get_expr(p.polwithcheck,c.oid)='club.scoped(tenant, venue)'
            AND has_table_privilege('club_payments',c.oid,'SELECT')
            AND has_table_privilege('club_payments',c.oid,'INSERT')
            AND NOT has_any_column_privilege('club_payments',c.oid,'UPDATE')
            AND NOT has_table_privilege('club_payments',c.oid,'DELETE,TRUNCATE')
            AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT,INSERT,UPDATE')
            AND NOT has_any_column_privilege('club_reports',c.oid,'SELECT,INSERT,UPDATE')
            AND NOT has_any_column_privilege('club_payment_input',c.oid,'SELECT,INSERT,UPDATE')
            AND NOT EXISTS (SELECT FROM pg_policy q WHERE q.polrelid=c.oid AND q.oid<>p.oid))
       OR (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include receipt-variants.sql
          ) AS known(is_copy,fn,body,compact) ON p.proname=known.fn AND known.is_copy=copied
          WHERE p.pronamespace='club'::regnamespace AND p.prokind='f' AND NOT p.proleakproof
            AND NOT p.proisstrict AND p.proparallel='u' AND p.pronargdefaults=0
            AND p.proowner=CASE WHEN p.proname='finance_cash' THEN 'club_reports'::regrole ELSE 'club_payments'::regrole END
            AND p.prosecdef=(p.proname<>'cash_expected')
            AND p.proconfig=ARRAY['search_path=pg_catalog, club']
            AND p.prolang=(SELECT oid FROM pg_language WHERE lanname=
                CASE WHEN p.proname='record_cash_event' THEN 'plpgsql' ELSE 'sql' END)
            AND p.provolatile=CASE WHEN p.proname='record_cash_event' THEN 'v' ELSE 's' END::"char"
            AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex') IN (known.body,known.compact)
            AND oidvectortypes(p.proargtypes)='integer, integer, '||CASE p.proname
                WHEN 'cash_expected' THEN 'uuid'
                WHEN 'record_cash_event' THEN 'text, text, uuid, text, uuid, uuid, bigint, text, text'
                WHEN 'finance_cash' THEN 'timestamp with time zone, bigint, bigint'
                ELSE 'text, uuid, uuid' END
            AND p.proacl::text=CASE p.proname
                WHEN 'cash_expected' THEN '{club_payments=X/club_payments}'
                WHEN 'record_cash_event' THEN '{club_payments=X/club_payments,club_payment_input=X/club_payments}'
                WHEN 'order_cash' THEN '{club_payments=X/club_payments,club_reports=X/club_payments}'
                ELSE '{club_reports=X/club_reports,club_runtime=X/club_reports}' END
            AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                            AND q.proname=p.proname AND q.oid<>p.oid))<>4
    THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;

    EXECUTE replace($cash$
-- include cash-review.sql
$cash$,'_review_rows(',CASE WHEN copied THEN '_issue_rows(' ELSE '_review_rows(' END);
END $source$;

-- include check-cash-page.sql
