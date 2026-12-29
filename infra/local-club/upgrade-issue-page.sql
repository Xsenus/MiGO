-- Only the staged, stopped LocalClub copy. Leave the old journal and every
-- existing caller in place, including the original four-argument projections.
DO $source$
DECLARE
    rules int;
    copied boolean;
    input record;
    stem text;
BEGIN
-- include report-source.sql

    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
               AND proname IN ('booking_issue_rows','seat_issue_rows','order_issue_page','finance_issue_page'))
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_reports','club_payments','club_runtime')
           AND rolcanlogin=(rolname='club_runtime') AND NOT rolsuper AND NOT rolbypassrls)<>3
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_payments','club_reports','club_runtime'))
       OR NOT EXISTS (SELECT FROM pg_index i WHERE i.indexrelid=to_regclass('club.payment_issue_recent')
             AND i.indrelid='club.payment_issue'::regclass AND i.indisvalid AND i.indisready
             AND pg_get_indexdef(i.indexrelid)='CREATE INDEX payment_issue_recent ON club.payment_issue USING btree (tenant, venue, order_id, recorded_at DESC, event_id, reason)')
    THEN RAISE EXCEPTION 'Expected earlier issue journal'; END IF;

    copied := EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
                      AND proname IN ('booking_journal_rows','seat_journal_rows'));
    IF (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace
        AND proname IN ('order_issues','finance_journal','report_enabled'))<>3 OR
       (SELECT count(*) FROM pg_proc p
        WHERE p.oid IN (to_regprocedure('club.order_issues(int,int,text,uuid,uuid)'),
                        to_regprocedure('club.finance_journal(int,int,timestamptz,timestamptz)'),
                        to_regprocedure('club.report_enabled()'))
          AND proowner=CASE WHEN proname='order_issues' THEN 'club_payments'::regrole ELSE 'club_reports'::regrole END
          AND prokind='f' AND provolatile='s' AND proparallel='u' AND NOT proleakproof AND NOT proisstrict
          AND pronargdefaults=0 AND prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
          AND proconfig=ARRAY['search_path=pg_catalog, club'] AND prosecdef=(proname<>'report_enabled')
          AND proacl::text=CASE proname
              WHEN 'finance_journal' THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
              WHEN 'order_issues' THEN '{club_payments=X/club_payments,club_reports=X/club_payments}'
              ELSE '{club_reports=X/club_reports}' END
          AND encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=CASE proname
              WHEN 'order_issues' THEN '15f9198c1fc90a041f3e4379f814f1b4860469e0bfa3cdb2737a73d015d4f4ab'
              WHEN 'finance_journal' THEN CASE WHEN copied THEN 'fb251113b354474f6430d1eb1d9834989aabcd9865afe00b2efb90d909820b50'
                                               ELSE '4a0a6d051717f59728b01695c504413cabbfc49ac2aa8c85d07aa1b5b7e7846d' END
              ELSE '032f3bf8f02b5d6957e6ae61e7ad72a0d2af2c2d0db6fac5f69b712b54457520' END)<>3
    THEN RAISE EXCEPTION 'Expected earlier issue journal'; END IF;

    FOREACH stem IN ARRAY ARRAY['booking','seat'] LOOP
        SELECT p.* INTO STRICT input FROM pg_proc p WHERE p.pronamespace='club'::regnamespace
            AND p.proname=stem||CASE WHEN copied THEN '_journal_rows' ELSE '_review_rows' END;
        IF NOT EXISTS (
            SELECT FROM (VALUES
-- include journal-variants.sql
            ) AS known(kind,arity,arguments,defaults,fingerprint)
            WHERE known.kind=stem AND known.arity=input.pronargs AND (NOT copied OR input.pronargs=4)
              AND known.fingerprint=encode(sha256(convert_to(replace(input.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
              AND input.proowner='club_reports'::regrole AND input.prokind='f' AND NOT input.prosecdef
              AND input.provolatile='s' AND NOT input.proisstrict AND NOT input.proleakproof AND input.proparallel='u'
              AND input.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
              AND input.proconfig=ARRAY['search_path=pg_catalog, club']
              AND input.proacl::text='{club_reports=X/club_reports}' AND input.pronargdefaults=input.pronargs-4
              AND oidvectortypes(input.proargtypes)=known.arguments
              AND pg_get_expr(input.proargdefaults,0) IS NOT DISTINCT FROM known.defaults)
        THEN RAISE EXCEPTION 'Expected earlier issue journal'; END IF;
    END LOOP;
EXCEPTION WHEN no_data_found OR too_many_rows THEN RAISE EXCEPTION 'Expected earlier issue journal';
END $source$;

-- include issue-rows.sql
-- include issue-page.sql

DO $verify$
DECLARE
    payment record;
    preview record;
    part record;
    visible record;
    cursor_at timestamptz;
    marker bytea;
    pos int;
    edge int;
    first_slot constant timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
BEGIN
    IF (SELECT count(*) FROM pg_proc p
        WHERE p.oid IN ('club.booking_issue_rows(int,int,timestamptz,timestamptz,bigint,boolean)'::regprocedure,
                        'club.seat_issue_rows(int,int,timestamptz,timestamptz,bigint,bigint,boolean)'::regprocedure,
                        'club.order_issue_page(int,int,text,uuid,uuid,timestamptz,bytea)'::regprocedure,
                        'club.finance_issue_page(int,int,timestamptz,bigint,bigint,timestamptz,bytea)'::regprocedure)
          AND proowner=CASE WHEN proname='order_issue_page' THEN 'club_payments'::regrole ELSE 'club_reports'::regrole END
          AND provolatile='s' AND proconfig=ARRAY['search_path=pg_catalog, club']
          AND prosecdef=(proname IN ('finance_issue_page','order_issue_page'))
          AND proacl::text=CASE proname
              WHEN 'finance_issue_page' THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
              WHEN 'order_issue_page' THEN '{club_payments=X/club_payments,club_reports=X/club_payments}'
              ELSE '{club_reports=X/club_reports}' END)<>4
    THEN RAISE EXCEPTION 'Unexpected journal permissions'; END IF;

    SET LOCAL club.tenant='1';
    SET LOCAL club.venue='1';
    SET LOCAL club.actor='owner';
    -- Independent ordering of the underlying evidence, including the sentinel
    -- just beyond each boundary. No provider details leave the transaction.
    FOR payment IN
        WITH evidence AS MATERIALIZED (
            SELECT o.kind,o.entry_id,o.item_id,
                   array_agg(i.reason ORDER BY i.recorded_at DESC,i.event_id,i.reason) codes,
                   array_agg(i.recorded_at ORDER BY i.recorded_at DESC,i.event_id,i.reason) moments
            FROM club.payment_issue i JOIN club.payment_order o
                ON (o.tenant,o.venue,o.id)=(i.tenant,i.venue,i.order_id)
            WHERE (i.tenant,i.venue)=(1,1) GROUP BY o.id,o.kind,o.entry_id,o.item_id
        ), disputed AS MATERIALIZED (
            -- Resolve the original roster positions over the whole week,
            -- even beyond the old preview report's 501-row lookahead.
            SELECT 'booking' AS kind,b.entry_key,b.entry_key AS item_key,b.slot,b.ref,0::bigint seat
            FROM club.booking_issue_rows(1,1,first_slot,first_slot+interval '168 hours',0,true) b
            WHERE NOT b.matched
            UNION ALL
            SELECT 'seat',s.entry_key,s.item_key,s.slot,s.ref,s.seat_no
            FROM club.seat_issue_rows(1,1,first_slot,first_slot+interval '168 hours',0,0,true) s
            WHERE NOT s.matched
        )
        SELECT e.*,d.slot,d.ref,d.seat FROM evidence e LEFT JOIN disputed d
            ON (d.kind,d.entry_key,d.item_key)=(e.kind,e.entry_id,e.item_id)
    LOOP
        SET LOCAL club.actor='finance';
        SET LOCAL ROLE club_reports;
        SELECT * INTO preview FROM club.order_issues(1,1,payment.kind,payment.entry_id,payment.item_id);
        IF preview.codes IS DISTINCT FROM payment.codes[1:11] OR preview.moments IS DISTINCT FROM payment.moments[1:11]
        THEN RAISE EXCEPTION 'Issue history changed'; END IF;
        pos := 1;
        cursor_at := NULL;
        marker := NULL;
        LOOP
            edge := pos + CASE WHEN pos=1 THEN 19 ELSE 9 END;
            SELECT * INTO part FROM club.order_issue_page(1,1,payment.kind,payment.entry_id,payment.item_id,cursor_at,marker);
            IF NOT FOUND OR part.codes IS DISTINCT FROM payment.codes[pos:edge+1]
               OR part.moments IS DISTINCT FROM payment.moments[pos:edge+1]
               OR (part.continuation IS NULL)<>(edge>=cardinality(payment.codes))
            THEN RAISE EXCEPTION 'Issue history changed'; END IF;
            IF payment.ref IS NOT NULL THEN
                RESET ROLE;
                SET LOCAL ROLE club_runtime;
                SELECT * INTO visible FROM club.finance_issue_page(
                    1,1,payment.slot,payment.ref,payment.seat,cursor_at,marker);
                IF NOT FOUND OR visible IS DISTINCT FROM part THEN RAISE EXCEPTION 'Issue history changed'; END IF;
                RESET ROLE;
                SET LOCAL ROLE club_reports;
            END IF;
            EXIT WHEN part.continuation IS NULL;
            marker := part.continuation;
            cursor_at := payment.moments[edge];
            pos := edge+1;
        END LOOP;
        RESET ROLE;
    END LOOP;

    -- Verify the public row lookup on the original journal's visible week.
    SET LOCAL club.actor='finance';
    SET LOCAL ROLE club_runtime;
    IF EXISTS (
        SELECT FROM club.finance_journal(1,1,first_slot,first_slot+interval '168 hours') j
        LEFT JOIN LATERAL club.finance_issue_page(1,1,j.slot,j.ref,coalesce(j.seat_no,0),NULL,NULL) h ON true
        WHERE NOT j.matched AND j.codes IS NOT NULL AND (j.codes IS DISTINCT FROM h.codes[1:11] OR j.moments IS DISTINCT FROM h.moments[1:11]))
    THEN RAISE EXCEPTION 'Issue history changed'; END IF;
    RESET ROLE;
END $verify$;
