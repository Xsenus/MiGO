-- On a stopped copy only. Install the grouped projection or explicitly
-- refresh the original body while preserving its signature and grants.
DO $source$
DECLARE
    rules int;
    copied boolean;
BEGIN
-- include report-source.sql
-- include cash-source.sql
-- include cash-ledger-source.sql

    -- An order without a successful event must still appear. Only the
    -- unfiltered security-barrier view shipped with LocalClub has this shape.
    IF NOT EXISTS (SELECT FROM pg_class c
        WHERE c.oid=to_regclass('club.payment_evidence') AND c.relkind='v'
          AND c.relowner='club_payments'::regrole AND c.reloptions=ARRAY['security_barrier=true']
          AND has_table_privilege('club_reports',c.oid,'SELECT')
          AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT')
          AND NOT has_any_column_privilege('club_payment_input',c.oid,'SELECT')
          AND encode(sha256(convert_to(pg_get_viewdef(c.oid,false),'UTF8')),'hex')=
              '3a0b458123ec1830e40eb1cc3daa7c18cf860759ce7e821db685c0cab36e52d4')
    THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;

    IF @refresh_owner@ THEN
        -- Only replace the initial 93bcc46 projection (standard or separate
        -- private helpers). A second refresh, overload or drift is refused.
        IF NOT EXISTS (SELECT FROM pg_proc p
            WHERE p.oid=to_regprocedure('club.owner_cash_review(int,int,timestamptz,timestamptz)')
              AND p.prokind='f' AND NOT p.proleakproof AND NOT p.proisstrict AND p.proparallel='u'
              AND p.pronargdefaults=0 AND p.proowner='club_reports'::regrole AND p.prosecdef AND p.provolatile='s'
              AND p.proconfig=ARRAY['search_path=pg_catalog, club']
              AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
              AND p.proacl::text='{club_reports=X/club_reports,club_runtime=X/club_reports}'
              AND encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=
                  CASE WHEN copied THEN '9c816852a1c9bee43e86e5c595b3b5698fc38009c24187bc3f74924821fd5884'
                       ELSE '62946789980269116f2ec51e5d6662f545f2181ef2d247c6c1346fb11a348867' END
              AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                              AND q.proname=p.proname AND q.oid<>p.oid))
        THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;
    ELSIF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='owner_cash_review')
    THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;

    IF NOT EXISTS (SELECT FROM pg_proc p
          WHERE p.oid=to_regprocedure('club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint)')
            AND p.prokind='f' AND NOT p.proleakproof AND NOT p.proisstrict AND p.proparallel='u'
            AND p.pronargdefaults=0 AND p.proowner='club_reports'::regrole AND p.prosecdef AND p.provolatile='s'
            AND p.proconfig=ARRAY['search_path=pg_catalog, club']
            AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
            AND p.proacl::text='{club_reports=X/club_reports,club_runtime=X/club_reports}'
            AND encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=
                CASE WHEN copied THEN '@copied_page@' ELSE '@original_page@' END
            AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                            AND q.proname=p.proname AND q.oid<>p.oid))
    THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;

    EXECUTE replace($cash$
-- include owner-cash.sql
$cash$,'_review_rows(',CASE WHEN copied THEN '_issue_rows(' ELSE '_review_rows(' END);
END $source$;

-- Compare the aggregate with the private sources for each site. A second
-- pass counts each reason directly, independently of the SQL grouping sets.
DO $check$
DECLARE
    first_slot constant timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
    until_slot constant timestamptz := first_slot+interval '168 hours';
    site record;
    expected jsonb[];
    actual jsonb[];
    reference text := $reference$
        WITH items AS MATERIALIZED (
            SELECT 'booking' AS kind,b.reason,b.entry_key,b.entry_key AS item_key
            FROM club.booking_review_rows($1,$2,$3,$4,0,true) b
            UNION ALL
            SELECT 'seat',s.reason,s.entry_key,s.item_key FROM club.seat_review_rows($1,$2,$3,$4,0,0,true) s
        ), outcomes AS (
            SELECT CASE WHEN d.reason IS NULL THEN d.status ELSE 'flagged' END AS state
            FROM items i CROSS JOIN LATERAL club.order_cash($1,$2,i.kind,i.entry_key,i.item_key) d
        ), rows AS (
            SELECT NULL::text AS reason,jsonb_build_array(NULL,
                   (SELECT count(*) FROM items WHERE kind='booking'),(SELECT count(*) FROM items WHERE kind='seat'),
                   count(*),count(*) FILTER (WHERE state='confirmed'),count(*) FILTER (WHERE state='pending'),
                   count(*) FILTER (WHERE state='unknown'),count(*) FILTER (WHERE state='declined'),
                   count(*) FILTER (WHERE state='flagged')) AS counts FROM outcomes
            UNION ALL
            SELECT reason,jsonb_build_array(reason,count(*) FILTER (WHERE kind='booking'),
                   count(*) FILTER (WHERE kind='seat'),NULL,NULL,NULL,NULL,NULL,NULL)
            FROM items WHERE reason IS NOT NULL GROUP BY reason
        )
        SELECT array_agg(counts ORDER BY reason NULLS FIRST) FROM rows
    $reference$;
BEGIN
    IF NOT EXISTS (SELECT FROM pg_proc
        WHERE oid='club.owner_cash_review(int,int,timestamptz,timestamptz)'::regprocedure
          AND proowner='club_reports'::regrole AND prosecdef AND provolatile='s'
          AND proconfig=ARRAY['search_path=pg_catalog, club']
          AND proacl::text='{club_reports=X/club_reports,club_runtime=X/club_reports}')
    THEN RAISE EXCEPTION 'Expected earlier cash module'; END IF;
    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='booking_issue_rows')
    THEN reference := replace(reference,'_review_rows(','_issue_rows('); END IF;

    SET LOCAL club.actor='owner';
    FOR site IN
        SELECT tenant,venue,bool_or(actor='owner' AND enabled AND NOT archived) AS visible
        FROM club.access GROUP BY tenant,venue ORDER BY tenant,venue
    LOOP
        PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true);
        expected := NULL;
        IF site.visible THEN
            SET LOCAL ROLE club_reports;
            EXECUTE reference INTO expected USING site.tenant,site.venue,first_slot,until_slot;
            RESET ROLE;
            IF expected IS NULL THEN RAISE EXCEPTION 'Cash rows changed'; END IF;
        END IF;
        SET LOCAL ROLE club_runtime;
        SELECT array_agg(jsonb_build_array(r.reason,r.bookings,r.seats,r.documents,r.confirmed,r.pending,
                         r.unknown_count,r.declined,r.flagged) ORDER BY r.reason NULLS FIRST)
          INTO actual FROM club.owner_cash_review(site.tenant,site.venue,first_slot,until_slot) r;
        RESET ROLE;
        IF actual IS DISTINCT FROM expected THEN RAISE EXCEPTION 'Cash rows changed'; END IF;
    END LOOP;
END $check$;
