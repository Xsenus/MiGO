-- Only a stopped, temporary LocalClub copy. Existing projections keep their
-- names, signatures, grants and bodies. Never infer a cash event from payment.
DO $source$
DECLARE
    rules int;
    copied boolean;
BEGIN
-- include report-source.sql

    IF to_regclass('club.cash_event') IS NOT NULL OR EXISTS (
        SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
        AND proname IN ('cash_expected','order_cash','finance_cash','finance_cash_page','record_cash_event'))
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN
          ('club_reports','club_payments','club_runtime','club_payment_input')
          AND rolcanlogin=(rolname='club_runtime') AND NOT rolsuper AND NOT rolbypassrls)<>4
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_payments','club_reports','club_runtime','club_payment_input'))
       OR (SELECT count(*) FROM pg_class c JOIN pg_policy p ON p.polrelid=c.oid
          WHERE c.relnamespace='club'::regnamespace AND c.relname IN ('payment_event','refund_part','refund_event')
            AND c.relkind='r' AND c.relowner=current_user::regrole AND c.relrowsecurity AND c.relforcerowsecurity
            AND p.polpermissive AND p.polcmd='*' AND p.polroles=ARRAY['club_payments'::regrole::oid]
            AND pg_get_expr(p.polqual,c.oid)='club.scoped(tenant, venue)'
            AND pg_get_expr(p.polwithcheck,c.oid)='club.scoped(tenant, venue)'
            AND has_table_privilege('club_payments',c.oid,'SELECT')
            AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT')
            AND NOT has_any_column_privilege('club_reports',c.oid,'SELECT')
            AND NOT has_any_column_privilege('club_payment_input',c.oid,'SELECT')
            AND NOT EXISTS (SELECT FROM pg_policy q WHERE q.polrelid=c.oid AND q.oid<>p.oid))<>3
    THEN RAISE EXCEPTION 'Expected pre-cash LocalClub'; END IF;

    copied := EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
                      AND proname IN ('booking_issue_rows','seat_issue_rows'));
    IF (SELECT count(*) FROM pg_proc p JOIN (VALUES
-- include cash-variants.sql
        ) AS known(is_copy,fn,body) ON p.proname=known.fn AND known.is_copy=copied
        WHERE p.pronamespace='club'::regnamespace AND p.proowner='club_reports'::regrole
          AND p.prokind='f' AND p.provolatile='s' AND NOT p.proleakproof AND NOT p.proisstrict AND p.proparallel='u'
          AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
          AND p.proconfig=ARRAY['search_path=pg_catalog, club']
          AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=known.body
          AND p.prosecdef=(p.proname='finance_issue_page')
          AND p.proacl::text=CASE WHEN p.prosecdef THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
                                  ELSE '{club_reports=X/club_reports}' END
          AND p.pronargs=CASE WHEN p.proname LIKE 'booking%' THEN 6 ELSE 7 END
          AND oidvectortypes(p.proargtypes)='integer, integer, timestamp with time zone, '||
              CASE WHEN p.prosecdef THEN 'bigint, bigint, timestamp with time zone, bytea'
                   WHEN p.proname LIKE 'booking%' THEN 'timestamp with time zone, bigint, boolean'
                   ELSE 'timestamp with time zone, bigint, bigint, boolean' END
          AND pg_get_expr(p.proargdefaults,0) IS NOT DISTINCT FROM
              CASE WHEN p.prosecdef THEN NULL WHEN p.proname LIKE 'booking%' THEN '0, false' ELSE '0, 0, false' END
          AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                          AND q.proname=p.proname AND q.oid<>p.oid))<>3
       OR NOT EXISTS (SELECT FROM pg_proc WHERE oid=to_regprocedure('club.report_enabled()')
          AND proowner='club_reports'::regrole AND NOT prosecdef AND provolatile='s'
          AND proconfig=ARRAY['search_path=pg_catalog, club'] AND proacl::text='{club_reports=X/club_reports}'
          AND encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=
              '032f3bf8f02b5d6957e6ae61e7ad72a0d2af2c2d0db6fac5f69b712b54457520')
    THEN RAISE EXCEPTION 'Expected pre-cash LocalClub'; END IF;

    -- Only literal DDL from this build. Pick the same private projections as
    -- the validated issue page, including a club upgraded from the early journal.
    EXECUTE replace($cash$
-- include cash-receipts.sql
$cash$,'_review_rows(',CASE WHEN copied THEN '_issue_rows(' ELSE '_review_rows(' END);
END $source$;

DO $check$
DECLARE
    original record;
    documents jsonb;
    first_slot constant timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
BEGIN
    IF EXISTS (SELECT FROM club.cash_event)
       OR NOT EXISTS (SELECT FROM pg_class WHERE oid='club.cash_event'::regclass
                      AND relrowsecurity AND relforcerowsecurity AND relowner=current_user::regrole)
       OR has_any_column_privilege('club_runtime','club.cash_event','SELECT,INSERT,UPDATE')
       OR has_any_column_privilege('club_payment_input','club.cash_event','SELECT,INSERT,UPDATE')
       OR has_table_privilege('club_payments','club.cash_event','UPDATE,DELETE,TRUNCATE')
       OR (SELECT count(*) FROM pg_proc p WHERE p.pronamespace='club'::regnamespace
          AND proname IN ('cash_expected','record_cash_event','order_cash','finance_cash','finance_cash_page')
          AND proowner=CASE WHEN proname IN ('finance_cash','finance_cash_page') THEN 'club_reports'::regrole ELSE 'club_payments'::regrole END
          AND prosecdef=(proname<>'cash_expected') AND proconfig=ARRAY['search_path=pg_catalog, club']
          AND proacl::text=CASE proname
              WHEN 'cash_expected' THEN '{club_payments=X/club_payments}'
              WHEN 'record_cash_event' THEN '{club_payments=X/club_payments,club_payment_input=X/club_payments}'
              WHEN 'order_cash' THEN '{club_payments=X/club_payments,club_reports=X/club_payments}'
              ELSE '{club_reports=X/club_reports,club_runtime=X/club_reports}' END)<>5
    THEN RAISE EXCEPTION 'Expected pre-cash LocalClub'; END IF;

    SET LOCAL club.tenant='1';
    SET LOCAL club.venue='1';
    SET LOCAL club.actor='finance';
    SET LOCAL ROLE club_runtime;
    IF EXISTS (SELECT FROM club.finance_cash_page(1,1,first_slot,first_slot+interval '168 hours',0,0)
               WHERE verified_sale<>0 OR verified_refunds<>0 OR confirmed+unknown_count+declined+flagged<>0
                  OR (pending=0)<>(sale=0))
    THEN RAISE EXCEPTION 'Cash rows changed'; END IF;
    RESET ROLE;
    -- Verify every order, including settled parts and orders outside the current
    -- week. There can be no known cash outcome before the first observation.
    IF EXISTS (
        WITH expected AS MATERIALIZED (
            SELECT id,'sale' AS kind,amount,1::bigint AS n FROM club.payment_order
            WHERE (tenant,venue,state)=(1,1,'confirmed')
            UNION ALL
            SELECT order_id,'refund',amount,1+row_number() OVER (PARTITION BY order_id ORDER BY created,request_id)
            FROM club.refund_part WHERE (tenant,venue,state)=(1,1,'confirmed')
        ), actual AS MATERIALIZED (
            SELECT o.id,c.operation,c.amount,c.ordinal,c.status,c.reason
            FROM club.payment_order o CROSS JOIN LATERAL club.order_cash(1,1,o.kind,o.entry_id,o.item_id) c
            WHERE (o.tenant,o.venue)=(1,1)
        )
        SELECT FROM expected e FULL JOIN actual a ON (e.id,e.n)=(a.id,a.ordinal)
        WHERE (e.kind,e.amount,'pending'::text) IS DISTINCT FROM (a.operation,a.amount,a.status)
           OR a.reason IS NOT NULL
    ) THEN RAISE EXCEPTION 'Cash rows changed'; END IF;

    -- Check public lookup for both kinds using independent public references.
    FOR original IN
        SELECT DISTINCT ON (o.kind) o.amount,o.kind,e.starts,e.number,coalesce(s.pos,0) AS seat,
               jsonb_build_array(jsonb_build_array('sale',o.amount,'pending',NULL)) ||
               coalesce((SELECT jsonb_agg(jsonb_build_array('refund',r.amount,'pending',NULL)
                                          ORDER BY r.created,r.request_id)
                         FROM club.refund_part r
                         WHERE (r.tenant,r.venue,r.order_id,r.state)=(1,1,o.id,'confirmed')),'[]'::jsonb) AS expected
        FROM club.payment_order o JOIN club.entry e ON (e.tenant,e.venue,e.id)=(o.tenant,o.venue,o.entry_id)
        LEFT JOIN club.game g ON (g.tenant,g.venue,g.id)=(o.tenant,o.venue,o.entry_id) AND o.kind='seat'
        LEFT JOIN LATERAL jsonb_array_elements(g.roster->'Seats') WITH ORDINALITY AS s(item,pos)
            ON (s.item->>'Id')::uuid=o.item_id
        WHERE (o.tenant,o.venue,o.state)=(1,1,'confirmed') AND e.starts>=first_slot
          AND e.starts<first_slot+interval '168 hours' AND (o.kind='booking' OR s.pos IS NOT NULL)
        ORDER BY o.kind,e.starts,e.number,s.pos
    LOOP
        SET LOCAL ROLE club_runtime;
        SELECT jsonb_agg(jsonb_build_array(c.operation,c.amount,c.status,c.reason) ORDER BY c.ordinal)
          INTO documents FROM club.finance_cash(1,1,original.starts,original.number,original.seat) c;
        RESET ROLE;
        IF documents IS DISTINCT FROM original.expected
        THEN RAISE EXCEPTION 'Cash rows changed'; END IF;
    END LOOP;
END $check$;
