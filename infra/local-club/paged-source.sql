    -- A fresh paged club uses the review inputs. An upgraded club has a
    -- separate pair for pages and keeps its pre-page reports unchanged.
    original_pages := NOT EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
                                  AND proname IN ('booking_page_rows','seat_page_rows'));
    IF NOT EXISTS (SELECT FROM pg_index i WHERE i.indexrelid=to_regclass('club.entry_report_page')
         AND i.indrelid='club.entry'::regclass AND i.indisvalid AND i.indisready AND i.indisunique
         AND pg_get_indexdef(i.indexrelid)='CREATE UNIQUE INDEX entry_report_page ON club.entry USING btree (tenant, venue, starts, number)')
    THEN RAISE EXCEPTION 'Expected paged LocalClub journal'; END IF;

    page_names := CASE WHEN original_pages THEN ARRAY['booking_review_rows','seat_review_rows','finance_page']
                       ELSE ARRAY['booking_page_rows','seat_page_rows','finance_page'] END;
    SELECT jsonb_object_agg(proname,encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex'))
    INTO bodies FROM pg_proc p
    WHERE pronamespace='club'::regnamespace AND proname=ANY(page_names)
      AND proowner='club_reports'::regrole AND prokind='f' AND provolatile='s'
      AND prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
      AND proconfig=ARRAY['search_path=pg_catalog, club']
      AND NOT proisstrict AND NOT proleakproof AND proparallel='u'
      AND prosecdef=(proname='finance_page')
      AND proacl::text=CASE WHEN prosecdef THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
                           ELSE '{club_reports=X/club_reports}' END
      AND oidvectortypes(proargtypes)='integer, integer, timestamp with time zone, timestamp with time zone, bigint' ||
          CASE proname WHEN page_names[1] THEN '' WHEN page_names[2] THEN ', bigint' ELSE ', bigint, boolean' END
      AND pronargdefaults=CASE proname WHEN page_names[1] THEN 1 WHEN page_names[2] THEN 2 ELSE 0 END
      AND pg_get_expr(proargdefaults,0) IS NOT DISTINCT FROM
          CASE proname WHEN page_names[1] THEN '0' WHEN page_names[2] THEN '0, 0' END;
    IF bodies IS DISTINCT FROM jsonb_build_object(
        page_names[1],'ad5453c9a568fcdc0c9be1ff4c248f9162eb946e2ba3ecafdb1e3a926d1c3b71',
        page_names[2],'8fd64422a33f6be59a16b4b267d9f4eb62ae50608f23fc78def2501e8a255a64',
        'finance_page',CASE WHEN original_pages THEN '4a4f6cfec0f29e9bf0f12b81a907fbc752278644d3817310e772e8d583380a85'
                            ELSE '65bfcb0a7bb0f27af27459aa0d43661675505ccdb0072f887167084cca2a343e' END)
        OR (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname=ANY(page_names))<>3
    THEN RAISE EXCEPTION 'Expected paged LocalClub journal'; END IF;
