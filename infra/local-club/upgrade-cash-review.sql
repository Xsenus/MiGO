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

DO $check$
DECLARE
    from_slot timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
    until_slot constant timestamptz := from_slot+interval '168 hours';
    prev_ref bigint := 0;
    prev_seat bigint := 0;
    expected jsonb[];
    actual jsonb[];
    reference text := $reference$
        WITH entries AS MATERIALIZED (
            SELECT b.slot,b.ref,NULL::bigint AS seat,b.amount,b.state,b.payment_state,b.matched,b.provider,
                   'booking' AS kind,b.entry_key,b.entry_key AS item_key
            FROM club.booking_review_rows(1,1,$1,$2,$3) b
            UNION ALL
            SELECT s.slot,s.ref,s.seat_no,s.amount,s.state,s.payment_state,s.matched,s.provider,
                   'seat',s.entry_key,s.item_key
            FROM club.seat_review_rows(1,1,$1,$2,$3,$4) s
            ORDER BY 1,2,3 LIMIT 501
        )
        SELECT array_agg(jsonb_build_array(e.slot,e.ref,e.seat,e.amount,e.state,e.payment_state,e.matched,e.provider,
                    r.sale,r.refunds,r.verified_sale,r.verified_refunds,r.confirmed,r.pending,r.unknowns,r.declined,r.flagged)
                         ORDER BY e.slot,e.ref,e.seat)
        FROM entries e CROSS JOIN LATERAL (
            SELECT coalesce(max(amount) FILTER (WHERE ordinal=1),0) AS sale,
                   coalesce(sum(amount) FILTER (WHERE ordinal>1),0) AS refunds,
                   coalesce(max(amount) FILTER (WHERE ordinal=1 AND outcome='confirmed'),0) AS verified_sale,
                   coalesce(sum(amount) FILTER (WHERE ordinal>1 AND outcome='confirmed'),0) AS verified_refunds,
                   count(*) FILTER (WHERE outcome='confirmed') AS confirmed,
                   count(*) FILTER (WHERE outcome='pending') AS pending,
                   count(*) FILTER (WHERE outcome='unknown') AS unknowns,
                   count(*) FILTER (WHERE outcome='declined') AS declined,
                   count(*) FILTER (WHERE outcome='flagged') AS flagged
            FROM (SELECT d.ordinal,d.amount,CASE WHEN d.reason IS NULL THEN d.status ELSE 'flagged' END AS outcome
                  FROM club.order_cash(1,1,e.kind,e.entry_key,e.item_key) d) docs
        ) r
    $reference$;
BEGIN
    IF NOT EXISTS (SELECT FROM pg_proc
        WHERE oid='club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint)'::regprocedure
          AND proowner='club_reports'::regrole AND prosecdef AND provolatile='s'
          AND proconfig=ARRAY['search_path=pg_catalog, club']
          AND proacl::text='{club_reports=X/club_reports,club_runtime=X/club_reports}')
    THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;
    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='booking_issue_rows')
    THEN reference := replace(reference,'_review_rows(','_issue_rows('); END IF;

    SET LOCAL club.tenant='1';
    SET LOCAL club.venue='1';
    SET LOCAL club.actor='finance';
    LOOP
        SET LOCAL ROLE club_reports;
        EXECUTE reference INTO expected USING from_slot,until_slot,prev_ref,prev_seat;
        RESET ROLE;
        SET LOCAL ROLE club_runtime;
        SELECT array_agg(jsonb_build_array(p.slot,p.ref,p.seat_no,p.amount,p.state,p.payment_state,p.matched,p.provider,
                   p.sale,p.refunds,p.verified_sale,p.verified_refunds,p.confirmed,p.pending,p.unknown_count,p.declined,p.flagged)
                         ORDER BY p.slot,p.ref,p.seat_no)
          INTO actual FROM club.finance_cash_page(1,1,from_slot,until_slot,prev_ref,prev_seat) p;
        RESET ROLE;
        IF actual IS DISTINCT FROM expected THEN RAISE EXCEPTION 'Cash rows changed'; END IF;
        EXIT WHEN coalesce(cardinality(expected),0)<=500;
        -- The 501st row is a sentinel and must lead the next part.
        from_slot := (expected[500]->>0)::timestamptz;
        prev_ref := (expected[500]->>1)::bigint;
        prev_seat := coalesce((expected[500]->>2)::bigint,0);
    END LOOP;
END $check$;
