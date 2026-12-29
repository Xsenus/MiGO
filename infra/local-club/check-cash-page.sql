-- Offline verification for both receipt upgrades. Reset the cursor and the
-- previous sentinel for each site, including sites sharing booking UUIDs.
DO $check$
DECLARE
    first_slot constant timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
    until_slot constant timestamptz := first_slot+interval '168 hours';
    site record;
    from_slot timestamptz;
    prev_ref bigint;
    prev_seat bigint;
    sentinel jsonb;
    expected jsonb[];
    actual jsonb[];
    reference text := $reference$
        WITH entries AS MATERIALIZED (
            SELECT b.slot,b.ref,NULL::bigint AS seat,b.amount,b.state,b.payment_state,b.matched,b.provider,
                   'booking' AS kind,b.entry_key,b.entry_key AS item_key
            FROM club.booking_review_rows($5,$6,$1,$2,$3) b
            UNION ALL
            SELECT s.slot,s.ref,s.seat_no,s.amount,s.state,s.payment_state,s.matched,s.provider,
                   'seat',s.entry_key,s.item_key
            FROM club.seat_review_rows($5,$6,$1,$2,$3,$4) s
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
                  FROM club.order_cash($5,$6,e.kind,e.entry_key,e.item_key) d) docs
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

    SET LOCAL club.actor='finance';
    FOR site IN
        SELECT tenant,venue,bool_or(actor='finance' AND enabled AND NOT archived) AS visible
        FROM club.access GROUP BY tenant,venue ORDER BY tenant,venue
    LOOP
        PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true);
        from_slot := first_slot;
        prev_ref := 0;
        prev_seat := 0;
        sentinel := NULL;
        LOOP
            SET LOCAL ROLE club_reports;
            EXECUTE reference INTO expected USING from_slot,until_slot,prev_ref,prev_seat,site.tenant,site.venue;
            RESET ROLE;
            SET LOCAL ROLE club_runtime;
            SELECT array_agg(jsonb_build_array(p.slot,p.ref,p.seat_no,p.amount,p.state,p.payment_state,p.matched,p.provider,
                       p.sale,p.refunds,p.verified_sale,p.verified_refunds,p.confirmed,p.pending,p.unknown_count,p.declined,p.flagged)
                             ORDER BY p.slot,p.ref,p.seat_no)
              INTO actual FROM club.finance_cash_page(site.tenant,site.venue,from_slot,until_slot,prev_ref,prev_seat) p;
            RESET ROLE;
            IF actual IS DISTINCT FROM expected OR (NOT site.visible AND actual IS NOT NULL)
               OR (sentinel IS NOT NULL AND actual[1] IS DISTINCT FROM sentinel)
            THEN RAISE EXCEPTION 'Cash rows changed'; END IF;
            EXIT WHEN coalesce(cardinality(expected),0)<=500;
            sentinel := expected[501];
            from_slot := (expected[500]->>0)::timestamptz;
            prev_ref := (expected[500]->>1)::bigint;
            prev_seat := coalesce((expected[500]->>2)::bigint,0);
        END LOOP;
    END LOOP;
END $check$;
