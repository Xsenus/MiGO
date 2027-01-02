-- Opt-in, stopped private LocalClub copy only. The legacy route requires
-- the paired finance upgrade earlier in this same transaction. The normal
-- route accepts only the classified pair from 4d8ec8e / 229279a.
DO $source$
DECLARE
    metadata jsonb;
    signatures text[];
    rules int;
BEGIN
    SELECT jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY p.oid),
           array_agg(encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                     ORDER BY p.proname)
    INTO metadata,signatures
    FROM pg_proc p JOIN pg_roles r ON p.proowner=r.oid
    WHERE p.pronamespace='club'::regnamespace
      AND p.oid IN (to_regprocedure('club.reconciliation(int,int,timestamptz,timestamptz)'),
                    to_regprocedure('club.seat_reconciliation(int,int,timestamptz,timestamptz)'),
                    to_regprocedure('club.court_hours(int,int,timestamptz,timestamptz)'),
                    to_regprocedure('club.report_enabled()'))
      AND r.rolname='club_reports' AND NOT r.rolcanlogin AND NOT r.rolsuper AND NOT r.rolbypassrls
      AND p.prokind='f' AND p.provolatile='s' AND p.prosecdef=(p.proname<>'report_enabled')
      AND p.proconfig=ARRAY['search_path=pg_catalog, club']
      AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
      AND NOT p.proisstrict AND NOT p.proleakproof AND p.proparallel='u'
      AND p.proacl::text=CASE WHEN p.proname='report_enabled' THEN '{club_reports=X/club_reports}'
          ELSE '{club_reports=X/club_reports,club_runtime=X/club_reports}' END;

    IF signatures IS DISTINCT FROM ARRAY[
        'fbc6bfa2829720eb3b0070a52a3ed567ebc86f4d505d895bbd0a16f0b7f198ad',
        CASE WHEN @legacy@ THEN 'f7c2c868a8d8a4e4de5c510d553a16214689e7805d8cbae69770dc9421c5c781'
             ELSE '5985685896c0b420e0aa178b0c945e5c1f5c2326881031d92475eb58696f697d' END,
        '032f3bf8f02b5d6957e6ae61e7ad72a0d2af2c2d0db6fac5f69b712b54457520',
        CASE WHEN @legacy@ THEN '84bccace1f506f07c4a51f67622b27b455160578147b2351f960a6ae7de48229'
             ELSE '55fca47683533ceb7db38865d618a05d89365d81c5c6a550ef8f6751e80cc4c4' END]
        OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
                   AND proname IN ('booking_review_rows','seat_review_rows','review_totals','finance_reasons'))
        OR NOT EXISTS (SELECT FROM pg_roles WHERE rolname='club_runtime'
                       AND rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)
        OR EXISTS (SELECT FROM pg_auth_members WHERE roleid='club_reports'::regrole)
    THEN RAISE EXCEPTION 'Expected classified LocalClub reports'; END IF;

    SELECT count(*) INTO rules
    FROM (VALUES ('entry','report_entry'),('receipt','report_event'),('refund_ack','report_ack'),
                 ('game','report_game'),('play_log','report_log'),('game_refund','report_refund'),
                 ('game_refund_ack','report_seat_ack')) AS old(relation,policy)
    JOIN pg_class c ON c.relnamespace='club'::regnamespace AND c.relname=old.relation
    JOIN pg_policy p ON p.polrelid=c.oid AND p.polname=old.policy
    WHERE c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity
      AND p.polroles=ARRAY['club_reports'::regrole::oid] AND p.polpermissive AND p.polcmd='r'
      AND p.polwithcheck IS NULL
      AND pg_get_expr(p.polqual,p.polrelid)=CASE old.relation
        WHEN 'entry' THEN $rule$(club.scoped(tenant, venue) AND (club.actor() = ANY (ARRAY['owner'::text, 'finance'::text])) AND ( SELECT club.report_enabled() AS report_enabled))$rule$
        WHEN 'receipt' THEN $rule$(club.scoped(tenant, venue) AND (club.actor() = 'finance'::text) AND ( SELECT club.report_enabled() AS report_enabled))$rule$
        ELSE $rule$(club.allowed(tenant, venue) AND (club.actor() = 'finance'::text))$rule$ END;
    IF rules<>7 OR (SELECT count(*) FROM pg_policy p JOIN pg_class c ON p.polrelid=c.oid
        WHERE c.relnamespace='club'::regnamespace AND c.relname IN
          ('entry','receipt','refund_ack','game','play_log','game_refund','game_refund_ack')
          AND p.polroles && ARRAY[0::oid,'club_reports'::regrole::oid])<>7
    THEN RAISE EXCEPTION 'Expected classified LocalClub reports'; END IF;
    PERFORM set_config('club.previous_reports',metadata::text,true);
END $source$;

-- include report-policies.sql
-- include report-functions.sql

DO $result$
DECLARE
    metadata jsonb;
    added int;
BEGIN
    SELECT jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY p.oid) INTO metadata
    FROM pg_proc p WHERE p.oid IN (
        'club.reconciliation(int,int,timestamptz,timestamptz)'::regprocedure,
        'club.seat_reconciliation(int,int,timestamptz,timestamptz)'::regprocedure,
        'club.court_hours(int,int,timestamptz,timestamptz)'::regprocedure,
        'club.report_enabled()'::regprocedure);
    SELECT count(*) INTO added FROM pg_proc p
    WHERE p.oid IN ('club.booking_review_rows(int,int,timestamptz,timestamptz)'::regprocedure,
                    'club.seat_review_rows(int,int,timestamptz,timestamptz)'::regprocedure,
                    'club.review_totals(int,int,timestamptz,timestamptz)'::regprocedure,
                    to_regprocedure('club.finance_reasons(int,int,timestamptz,timestamptz)'))
      AND p.proowner='club_reports'::regrole AND p.prosecdef=(p.proname IN ('review_totals','finance_reasons'))
      AND p.proconfig=ARRAY['search_path=pg_catalog, club']
      AND p.proacl::text=CASE WHEN p.proname IN ('review_totals','finance_reasons')
          THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}' ELSE '{club_reports=X/club_reports}' END
      AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=(p.proname IN ('review_totals','finance_reasons'));
    IF added<>(3+@legacy@::int) OR metadata IS DISTINCT FROM current_setting('club.previous_reports')::jsonb
    THEN RAISE EXCEPTION 'Unexpected owner summary metadata'; END IF;
END $result$;
