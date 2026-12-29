DO $source$
DECLARE
    bodies jsonb;
    keyed boolean;
    legacy boolean;
    rules int;
    reports text[] := ARRAY['booking_review_rows','seat_review_rows','report_enabled','review_totals',
                            'reconciliation','seat_reconciliation','finance_reasons','court_hours'];
    copied boolean;
    original_pages boolean := false;
    page_names text[];
    journal_names text[] := ARRAY['booking_journal_rows','seat_journal_rows','order_issues','finance_journal'];
BEGIN
    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
               AND proname IN ('complete_review','booking_period_rows','seat_period_rows'))
        OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_reports','club_payments','club_runtime')
            AND rolcanlogin=(rolname='club_runtime') AND NOT rolsuper AND NOT rolbypassrls)<>3
        OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                   WHERE r.rolname IN ('club_payments','club_reports','club_runtime'))
    THEN RAISE EXCEPTION 'Expected unpaged LocalClub journal'; END IF;

-- include page-source.sql

-- include report-source.sql

    -- A fresh journal (60cde45 through dcb9e78) uses the keyed review inputs.
    -- A journal installed by --issue-journal keeps the old public projections
    -- and has its own pair. Require a complete matching set in either case.
    SELECT jsonb_object_agg(proname,encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex'))
    INTO bodies FROM pg_proc p
    WHERE pronamespace='club'::regnamespace AND proname=ANY(journal_names)
      AND proowner=CASE WHEN proname='order_issues' THEN 'club_payments'::regrole ELSE 'club_reports'::regrole END
      AND prokind='f' AND provolatile='s' AND proparallel='u' AND NOT proleakproof AND NOT proisstrict
      AND pronargdefaults=0 AND prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
      AND proconfig=ARRAY['search_path=pg_catalog, club']
      AND prosecdef=(proname IN ('order_issues','finance_journal'))
      AND proacl::text=CASE proname
          WHEN 'finance_journal' THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
          WHEN 'order_issues' THEN '{club_payments=X/club_payments,club_reports=X/club_payments}'
          ELSE '{club_reports=X/club_reports}' END
      AND oidvectortypes(proargtypes)=CASE WHEN proname='order_issues' THEN 'integer, integer, text, uuid, uuid'
          ELSE 'integer, integer, timestamp with time zone, timestamp with time zone' END;
    copied := bodies ? 'booking_journal_rows';
    IF bodies IS DISTINCT FROM (jsonb_build_object(
        'order_issues','15f9198c1fc90a041f3e4379f814f1b4860469e0bfa3cdb2737a73d015d4f4ab',
        'finance_journal',CASE WHEN copied THEN 'fb251113b354474f6430d1eb1d9834989aabcd9865afe00b2efb90d909820b50'
                              ELSE '4a0a6d051717f59728b01695c504413cabbfc49ac2aa8c85d07aa1b5b7e7846d' END)
        || CASE WHEN copied THEN jsonb_build_object(
            'booking_journal_rows','636d9bff0e1c0a849fb09df7a19c2cee72def2bfa85d8e56d8e791358f29ff62',
            'seat_journal_rows','f9fa0dddd0a876be3e892549a59b6bf99a77abd0eafa3afbb5748fcf2fa95c93')
           ELSE '{}'::jsonb END)
        OR (NOT copied AND (NOT keyed OR legacy)) OR (original_pages AND copied)
        OR (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace
              AND proname=ANY(journal_names))<>(CASE WHEN copied THEN 4 ELSE 2 END)
        OR NOT EXISTS (SELECT FROM pg_index i WHERE i.indexrelid=to_regclass('club.payment_issue_recent')
             AND i.indrelid='club.payment_issue'::regclass AND i.indisvalid AND i.indisready
             AND pg_get_indexdef(i.indexrelid)='CREATE INDEX payment_issue_recent ON club.payment_issue USING btree (tenant, venue, order_id, recorded_at DESC, event_id, reason)')
        OR EXISTS (SELECT FROM club.entry WHERE number IS NULL OR number<=0)
    THEN RAISE EXCEPTION 'Expected unpaged LocalClub journal'; END IF;
END $source$;

-- include page-index.sql
-- include page-rows.sql
-- include finance-page.sql
-- include complete-review.sql

DO $result$
BEGIN
    IF (SELECT count(*) FROM pg_proc p
        WHERE p.oid IN ('club.booking_@variant@_rows(int,int,timestamptz,timestamptz,bigint,boolean)'::regprocedure,
                        'club.seat_@variant@_rows(int,int,timestamptz,timestamptz,bigint,bigint,boolean)'::regprocedure,
                        'club.complete_review(int,int,timestamptz,timestamptz)'::regprocedure,
                        'club.finance_page(int,int,timestamptz,timestamptz,bigint,bigint,boolean)'::regprocedure)
          AND proowner='club_reports'::regrole AND provolatile='s'
          AND proconfig=ARRAY['search_path=pg_catalog, club']
          AND prosecdef=(proname IN ('finance_page','complete_review'))
          AND proacl::text=CASE WHEN prosecdef THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
                               ELSE '{club_reports=X/club_reports}' END
          AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=(proname IN ('finance_page','complete_review')))<>4
       OR NOT EXISTS (SELECT FROM pg_index WHERE indexrelid='club.entry_report_page'::regclass
            AND indrelid='club.entry'::regclass AND indisvalid AND indisready AND indisunique)
    THEN RAISE EXCEPTION 'Unexpected page metadata'; END IF;
END $result$;

-- The old 501-row sentinel used a UUID tie-breaker within a busy hour.
-- Recompute its trusted pre-page projections without that cap and walk one
-- ordered cursor. Never use function text from the source database as SQL.
SET LOCAL ROLE club_reports;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
SET LOCAL club.actor='finance';
DO $compare$
DECLARE
    t constant int := 1;
    v constant int := 1;
    first_slot constant timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
    until_slot constant timestamptz := first_slot + interval '168 hours';
    scan_from timestamptz := first_slot;
    last_ref bigint := 0;
    last_seat bigint := 0;
    full_rows jsonb[];
    detail_rows jsonb[];
    expected jsonb;
    sentinel jsonb;
    bookings int := 0;
    seats int := 0;
    cause text;
    bucket int;
    totals jsonb := '{}'::jsonb;
    actual jsonb;
    reference_rows NO SCROLL CURSOR FOR
        WITH bookings(ref,slot,amount,state,payment_state,matched,provider,reason,entry_key) AS (
-- include reference-booking.sql
        ), seats(ref,slot,amount,state,payment_state,matched,provider,seat_no,reason,entry_key,item_key) AS (
-- include reference-seat.sql
        ), combined AS (
            SELECT b.*,NULL::bigint AS seat_no,b.entry_key AS item_key,'booking' AS kind FROM bookings b
            UNION ALL
            SELECT s.ref,s.slot,s.amount,s.state,s.payment_state,s.matched,s.provider,s.reason,s.entry_key,
                   s.seat_no,s.item_key,'seat' FROM seats s
        )
        SELECT to_jsonb(x) FROM (
            SELECT r.ref,r.slot,r.amount,r.state,r.payment_state,r.matched,r.provider,r.seat_no,r.reason,
                   i.codes,i.moments
            FROM combined r LEFT JOIN LATERAL club.order_issues(t,v,r.kind,r.entry_key,r.item_key) i ON NOT r.matched
            WHERE club.allowed(t,v)
        ) x ORDER BY x.slot,x.ref,x.seat_no;
BEGIN
    OPEN reference_rows;
    LOOP
        SELECT array_agg(to_jsonb(p) ORDER BY slot,ref,seat_no) INTO detail_rows
        FROM club.finance_page(t,v,scan_from,until_slot,last_ref,last_seat,true) p;
        SELECT array_agg(to_jsonb(p) ORDER BY slot,ref,seat_no) INTO full_rows
        FROM club.finance_page(t,v,scan_from,until_slot,last_ref,last_seat,false) p;
        IF cardinality(detail_rows) IS DISTINCT FROM cardinality(full_rows) OR cardinality(detail_rows)>501
           OR (detail_rows[501] IS NOT NULL AND full_rows[501] IS DISTINCT FROM
               (detail_rows[501] || jsonb_build_object('codes',NULL,'moments',NULL)))
           OR (sentinel IS NOT NULL AND sentinel IS DISTINCT FROM detail_rows[1])
        THEN RAISE EXCEPTION 'Unexpected page boundary'; END IF;
        FOR i IN 1..least(coalesce(cardinality(detail_rows),0),500) LOOP
            FETCH reference_rows INTO expected;
            IF NOT FOUND OR detail_rows[i] IS DISTINCT FROM expected OR full_rows[i] IS DISTINCT FROM
                (expected || jsonb_build_object('codes',NULL,'moments',NULL))
            THEN RAISE EXCEPTION 'Page changed report rows'; END IF;
            -- Only count checked rows. Never count the lookahead twice.
            IF expected->>'seat_no' IS NULL THEN
                bookings := bookings + 1;
                bucket := 0;
            ELSE
                seats := seats + 1;
                bucket := 1;
            END IF;
            cause := expected->>'reason';
            IF cause IS NOT NULL THEN
                IF NOT totals ? cause THEN
                    totals := totals || jsonb_build_object(cause,jsonb_build_array(0,0));
                END IF;
                totals := jsonb_set(totals,ARRAY[cause,bucket::text],
                    to_jsonb((totals->cause->>bucket)::int + 1));
            END IF;
        END LOOP;
        EXIT WHEN detail_rows[501] IS NULL;
        sentinel := detail_rows[501];
        scan_from := (detail_rows[500]->>'slot')::timestamptz;
        last_ref := (detail_rows[500]->>'ref')::bigint;
        last_seat := coalesce((detail_rows[500]->>'seat_no')::bigint,0);
    END LOOP;
    FETCH reference_rows INTO expected;
    IF FOUND THEN RAISE EXCEPTION 'Page lost report rows'; END IF;
    CLOSE reference_rows;
    PERFORM set_config('club.actor','owner',true);
    SELECT jsonb_object_agg_unique(coalesce(s.reason,''),jsonb_build_array(s.bookings,s.seats))
    INTO actual FROM club.complete_review(t,v,first_slot,until_slot) s;
    IF actual IS DISTINCT FROM (totals || jsonb_build_object('',jsonb_build_array(bookings,seats)))
    THEN RAISE EXCEPTION 'Owner totals changed'; END IF;
END $compare$;
RESET ROLE;
