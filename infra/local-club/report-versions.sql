    -- Original owner reports (736ccee..b9b2f5b) have no internal keys.
    -- Copies made with 60cde45 can have keys but no journal. The 7/8-column
    -- pair must have finance_reasons, the classified pair must not have it.
    SELECT jsonb_object_agg(proname,encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex'))
    INTO bodies FROM pg_proc p
    WHERE pronamespace='club'::regnamespace AND proname=ANY(reports)
      AND proowner='club_reports'::regrole AND prokind='f' AND provolatile='s'
      AND prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
      AND proconfig=ARRAY['search_path=pg_catalog, club']
      AND NOT proisstrict AND NOT proleakproof AND proparallel='u'
      AND prosecdef=(proname NOT IN ('report_enabled','booking_review_rows','seat_review_rows'))
      AND proacl::text=CASE WHEN prosecdef THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
                           ELSE '{club_reports=X/club_reports}' END
      AND oidvectortypes(proargtypes)=CASE WHEN proname='report_enabled' THEN ''
          ELSE 'integer, integer, timestamp with time zone, timestamp with time zone' END;
@before_legacy@    legacy := bodies ? 'finance_reasons';
    keyed := bodies->>'booking_review_rows'='636d9bff0e1c0a849fb09df7a19c2cee72def2bfa85d8e56d8e791358f29ff62';
    IF bodies IS DISTINCT FROM (jsonb_build_object(
        'report_enabled','032f3bf8f02b5d6957e6ae61e7ad72a0d2af2c2d0db6fac5f69b712b54457520',
        'court_hours','fbc6bfa2829720eb3b0070a52a3ed567ebc86f4d505d895bbd0a16f0b7f198ad',
        'review_totals','9af5215364a9db4480e0946b59f5062adb4cdc14acd442e6ba8fd8a793e95922',
        'booking_review_rows',CASE WHEN keyed THEN '636d9bff0e1c0a849fb09df7a19c2cee72def2bfa85d8e56d8e791358f29ff62'
                                  ELSE '7a614654965238f9ed894b4d55f825cfbf76be3a66cbdb3ad842cbe9c0d637a9' END,
        'seat_review_rows',CASE WHEN keyed THEN 'f9fa0dddd0a876be3e892549a59b6bf99a77abd0eafa3afbb5748fcf2fa95c93'
                               ELSE 'e6d33d4445e377803b5d2d37d0eaa2b564ba89c2492d141a74ffec8afc90a312' END,
        'reconciliation',CASE WHEN legacy THEN '46f5eda96dba54c116d519ac5683d2246c293341a5f5f07dc375f12e543a31a1'
                              WHEN keyed THEN 'f34a560657e3cdd8f8e7b61734f48c7d0e3520c1690ec844314a56c2eb0524b4'
                              ELSE '99653d2ca3c53bdc85416fa8e1e5dcefd3145af9db2b1355264b52d22f72c9fb' END,
        'seat_reconciliation',CASE WHEN legacy THEN '73d7b816f0c68e490b6bbffd69c8354b0f2c15d64622cd1bf40d36bc9301df5f'
                                   WHEN keyed THEN '016aef635f2ff64b21a984894ae88dc2bbe694f65a286601d28d2645ced59601'
                                   ELSE 'c2479cfae336c993bff04e2c402f656253825dbbcc8c31df2a2c039c372a514e' END)
        || CASE WHEN legacy THEN jsonb_build_object('finance_reasons',
             'b442822920046d32a7700e3379ef7871b6e4bdbef7931fbc0806ad9bcb985cd8') ELSE '{}'::jsonb END)
        OR (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname=ANY(reports))<>7+legacy::int
    THEN RAISE EXCEPTION 'Expected pre-journal LocalClub reports'; END IF;
@after_legacy@
