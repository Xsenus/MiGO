    -- Only the known standard and early-journal variants can supply keys for cash reports.
    IF (SELECT count(*) FROM pg_roles WHERE rolname IN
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
