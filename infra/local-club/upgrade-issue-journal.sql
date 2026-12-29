-- Opt-in addition on a stopped LocalClub copy. Never replace the projections
-- used by positional clients, and never infer compatibility from format alone.
DO $source$
DECLARE
    bodies jsonb;
    keyed boolean;
    legacy boolean;
    rules int;
    reports text[] := ARRAY['booking_review_rows','seat_review_rows','report_enabled','review_totals',
                            'reconciliation','seat_reconciliation','finance_reasons','court_hours'];
BEGIN
    IF to_regclass('club.payment_issue_recent') IS NOT NULL OR EXISTS (
        SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname IN
        ('finance_journal','order_issues','booking_journal_rows','seat_journal_rows'))
        OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_reports','club_payments','club_runtime')
            AND rolcanlogin=(rolname='club_runtime') AND NOT rolsuper AND NOT rolbypassrls)<>3
        OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                   WHERE r.rolname IN ('club_payments','club_reports','club_runtime'))
    THEN RAISE EXCEPTION 'Expected pre-journal LocalClub reports'; END IF;

-- include report-source.sql
END $source$;

-- include journal-rows.sql
-- include issue-journal.sql

DO $result$
DECLARE
    added int;
BEGIN
    SELECT count(*) INTO added FROM pg_proc p
    WHERE p.oid IN ('club.booking_journal_rows(int,int,timestamptz,timestamptz)'::regprocedure,
                    'club.seat_journal_rows(int,int,timestamptz,timestamptz)'::regprocedure,
                    'club.order_issues(int,int,text,uuid,uuid)'::regprocedure,
                    'club.finance_journal(int,int,timestamptz,timestamptz)'::regprocedure)
      AND p.proowner=CASE WHEN p.proname='order_issues' THEN 'club_payments'::regrole ELSE 'club_reports'::regrole END
      AND p.prosecdef=(p.proname IN ('order_issues','finance_journal'))
      AND p.proconfig=ARRAY['search_path=pg_catalog, club']
      AND p.proacl::text=CASE p.proname
          WHEN 'finance_journal' THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
          WHEN 'order_issues' THEN '{club_payments=X/club_payments,club_reports=X/club_payments}'
          ELSE '{club_reports=X/club_reports}' END
      AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=(p.proname='finance_journal');
    IF added<>4 OR NOT EXISTS (SELECT FROM pg_index WHERE indexrelid='club.payment_issue_recent'::regclass
            AND indrelid='club.payment_issue'::regclass AND indisvalid AND indisready)
    THEN RAISE EXCEPTION 'Unexpected journal metadata'; END IF;
END $result$;

-- Read one club week through the same bounded projections as the application.
-- Include matches before applying the 501-row sentinel. Do not copy evidence.
SET LOCAL ROLE club_runtime;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
SET LOCAL club.actor='finance';
DO $compare$
DECLARE
    lo timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
    hi timestamptz := lo + interval '168 hours';
    before_rows jsonb;
    after_rows jsonb;
BEGIN
    -- The positional 7/8-column reports expose the cause through a separate
    -- function. Plan only the branch supported by this installation. Keep
    -- duplicates, NULLs and the reason on each row, not just group totals.
    IF to_regprocedure('club.finance_reasons(int,int,timestamptz,timestamptz)') IS NOT NULL THEN
        SELECT jsonb_agg(r ORDER BY r.slot,r.ref,r.seat_no) INTO before_rows
        FROM club.finance_reasons(1,1,lo,hi) r;
    ELSE
        SELECT jsonb_agg(r ORDER BY r.slot,r.ref,r.seat_no) INTO before_rows
        FROM (
            SELECT ref,slot,state,payment_state,matched,NULL::bigint AS seat_no,reason
            FROM club.reconciliation(1,1,lo,hi)
            UNION ALL
            SELECT ref,slot,state,payment_state,matched,seat_no,reason
            FROM club.seat_reconciliation(1,1,lo,hi)
            ORDER BY slot,ref,seat_no LIMIT 501
        ) r;
    END IF;
    SELECT jsonb_agg(r ORDER BY r.slot,r.ref,r.seat_no) INTO after_rows
    FROM (
        SELECT ref,slot,state,payment_state,matched,seat_no,reason
        FROM club.finance_journal(1,1,lo,hi)
    ) r;
    IF before_rows IS DISTINCT FROM after_rows THEN RAISE EXCEPTION 'Journal changed report rows'; END IF;
END $compare$;
RESET ROLE;
