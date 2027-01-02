    -- The two longer signatures were checked alongside finance_page.
    -- Only the five original projections match the argument check above.
    IF original_pages THEN
        IF bodies IS DISTINCT FROM jsonb_build_object(
            'report_enabled','032f3bf8f02b5d6957e6ae61e7ad72a0d2af2c2d0db6fac5f69b712b54457520',
            'court_hours','fbc6bfa2829720eb3b0070a52a3ed567ebc86f4d505d895bbd0a16f0b7f198ad',
            'review_totals','9af5215364a9db4480e0946b59f5062adb4cdc14acd442e6ba8fd8a793e95922',
            'reconciliation','f34a560657e3cdd8f8e7b61734f48c7d0e3520c1690ec844314a56c2eb0524b4',
            'seat_reconciliation','016aef635f2ff64b21a984894ae88dc2bbe694f65a286601d28d2645ced59601')
           OR (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname=ANY(reports))<>7
        THEN RAISE EXCEPTION 'Expected paged LocalClub journal'; END IF;
        keyed := true;
        legacy := false;
    ELSE
