-- Opt-in addition on a stopped LocalClub copy. Never replace the projections
-- used by positional clients, and never infer compatibility from format alone.
DO $source$
DECLARE
    bodies jsonb;
    keyed boolean;
    legacy boolean;
    rules int;
    reports text[] := ARRAY['booking_review_rows','seat_review_rows','report_enabled','review_totals',
                            'reconciliation','seat_reconciliation','finance_reasons','court_hours'];
BEGIN
    IF to_regclass('club.payment_issue_recent') IS NOT NULL OR EXISTS (
        SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname IN
        ('finance_journal','order_issues','booking_journal_rows','seat_journal_rows'))
        OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_reports','club_payments','club_runtime')
            AND rolcanlogin=(rolname='club_runtime') AND NOT rolsuper AND NOT rolbypassrls)<>3
        OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                   WHERE r.rolname IN ('club_payments','club_reports','club_runtime'))
    THEN RAISE EXCEPTION 'Expected pre-journal LocalClub reports'; END IF;

    -- All three decisions are inputs to the new definer functions.
    IF (SELECT count(*) FROM pg_proc p
        WHERE p.pronamespace='club'::regnamespace AND p.proowner=current_user::regrole AND NOT p.prosecdef
          AND p.provolatile='s' AND NOT p.proisstrict AND p.proconfig IS NULL
          AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
          AND p.oid IN ('club.actor()'::regprocedure,'club.scoped(int,int)'::regprocedure,
                        'club.allowed(int,int)'::regprocedure)
          AND encode(sha256(convert_to(replace(prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=CASE proname
              WHEN 'actor' THEN 'affe8970d7797632002194ec54f80bc51dd3ef6da0231db6746206b108d23489'
              WHEN 'scoped' THEN '3112003046e904f544f9498225b70aa75c60faf7b08904d18e6157fb9ca3681a'
              WHEN 'allowed' THEN '70a3fea9ed88017bb2679c08153bd53c39755d13c5c44bfb0f45444f66f30cf2' END)<>3
    THEN RAISE EXCEPTION 'Expected pre-journal LocalClub reports'; END IF;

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
    legacy := bodies ? 'finance_reasons';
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

    -- Only the payment role can read either table. Check column grants too.
    IF (SELECT count(*) FROM pg_class c JOIN pg_policy p ON p.polrelid=c.oid
        WHERE c.relnamespace='club'::regnamespace AND c.relname IN ('payment_issue','payment_order')
          AND c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity AND c.relowner=current_user::regrole
          AND p.polname=CASE c.relname WHEN 'payment_issue' THEN 'scoped_issues' ELSE 'scoped_orders' END
          AND p.polpermissive AND p.polcmd='*' AND p.polroles=ARRAY['club_payments'::regrole::oid]
          AND pg_get_expr(p.polqual,c.oid)='club.scoped(tenant, venue)'
          AND pg_get_expr(p.polwithcheck,c.oid)='club.scoped(tenant, venue)'
          AND has_table_privilege('club_payments',c.oid,'SELECT')
          AND NOT has_any_column_privilege('club_reports',c.oid,'SELECT')
          AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT')
          AND NOT EXISTS (SELECT FROM pg_policy q WHERE q.polrelid=c.oid AND q.oid<>p.oid))<>2
       OR (SELECT count(*) FROM pg_constraint WHERE conrelid='club.payment_order'::regclass
           AND contype='u' AND convalidated AND pg_get_constraintdef(oid)='UNIQUE (tenant, venue, kind, entry_id, item_id)')<>1
       OR (SELECT count(*) FROM pg_constraint WHERE conrelid='club.payment_issue'::regclass AND convalidated
           AND pg_get_constraintdef(oid) IN ('PRIMARY KEY (tenant, venue, order_id, event_id, reason)',
             'FOREIGN KEY (tenant, venue, order_id) REFERENCES club.payment_order(tenant, venue, id)'))<>2
    THEN RAISE EXCEPTION 'Expected pre-journal LocalClub reports'; END IF;

    SELECT count(*) INTO rules
    FROM (VALUES ('entry','report_entry'),('receipt','report_event'),('refund_ack','report_ack'),
                 ('game','report_game'),('play_log','report_log'),('game_refund','report_refund'),
                 ('game_refund_ack','report_seat_ack')) AS old(relation,policy)
    JOIN pg_class c ON c.relnamespace='club'::regnamespace AND c.relname=old.relation
    JOIN pg_policy p ON p.polrelid=c.oid AND p.polname=old.policy
    WHERE c.relkind='r' AND c.relrowsecurity AND c.relforcerowsecurity
      AND p.polroles=ARRAY['club_reports'::regrole::oid] AND p.polpermissive AND p.polcmd='r'
      AND p.polwithcheck IS NULL
      AND NOT EXISTS (SELECT FROM pg_policy q WHERE q.polrelid=c.oid AND q.oid<>p.oid
                      AND q.polroles && ARRAY[0::oid,'club_reports'::regrole::oid])
      AND pg_get_expr(p.polqual,p.polrelid)=CASE WHEN old.relation IN ('entry','receipt')
        THEN $rule$(club.scoped(tenant, venue) AND (club.actor() = ANY (ARRAY['owner'::text, 'finance'::text])) AND ( SELECT club.report_enabled() AS report_enabled))$rule$
        ELSE $rule$(club.allowed(tenant, venue) AND (club.actor() = ANY (ARRAY['owner'::text, 'finance'::text])))$rule$ END;
    IF rules<>7 THEN RAISE EXCEPTION 'Expected pre-journal LocalClub reports'; END IF;
END $source$;

-- include journal-rows.sql
-- include issue-journal.sql

DO $result$
DECLARE
    added int;
BEGIN
    SELECT count(*) INTO added FROM pg_proc p
    WHERE p.oid IN ('club.booking_journal_rows(int,int,timestamptz,timestamptz)'::regprocedure,
                    'club.seat_journal_rows(int,int,timestamptz,timestamptz)'::regprocedure,
                    'club.order_issues(int,int,text,uuid,uuid)'::regprocedure,
                    'club.finance_journal(int,int,timestamptz,timestamptz)'::regprocedure)
      AND p.proowner=CASE WHEN p.proname='order_issues' THEN 'club_payments'::regrole ELSE 'club_reports'::regrole END
      AND p.prosecdef=(p.proname IN ('order_issues','finance_journal'))
      AND p.proconfig=ARRAY['search_path=pg_catalog, club']
      AND p.proacl::text=CASE p.proname
          WHEN 'finance_journal' THEN '{club_reports=X/club_reports,club_runtime=X/club_reports}'
          WHEN 'order_issues' THEN '{club_payments=X/club_payments,club_reports=X/club_payments}'
          ELSE '{club_reports=X/club_reports}' END
      AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=(p.proname='finance_journal');
    IF added<>4 OR NOT EXISTS (SELECT FROM pg_index WHERE indexrelid='club.payment_issue_recent'::regclass
            AND indrelid='club.payment_issue'::regclass AND indisvalid AND indisready)
    THEN RAISE EXCEPTION 'Unexpected journal metadata'; END IF;
END $result$;

-- Read one club week through the same bounded projections as the application.
-- Include matches before applying the 501-row sentinel. Do not copy evidence.
SET LOCAL ROLE club_runtime;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
SET LOCAL club.actor='finance';
DO $compare$
DECLARE
    lo timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
    hi timestamptz := lo + interval '168 hours';
    before_rows jsonb;
    after_rows jsonb;
BEGIN
    -- The positional 7/8-column reports expose the cause through a separate
    -- function. Plan only the branch supported by this installation. Keep
    -- duplicates, NULLs and the reason on each row, not just group totals.
    IF to_regprocedure('club.finance_reasons(int,int,timestamptz,timestamptz)') IS NOT NULL THEN
        SELECT jsonb_agg(r ORDER BY r.slot,r.ref,r.seat_no) INTO before_rows
        FROM club.finance_reasons(1,1,lo,hi) r;
    ELSE
        SELECT jsonb_agg(r ORDER BY r.slot,r.ref,r.seat_no) INTO before_rows
        FROM (
            SELECT ref,slot,state,payment_state,matched,NULL::bigint AS seat_no,reason
            FROM club.reconciliation(1,1,lo,hi)
            UNION ALL
            SELECT ref,slot,state,payment_state,matched,seat_no,reason
            FROM club.seat_reconciliation(1,1,lo,hi)
            ORDER BY slot,ref,seat_no LIMIT 501
        ) r;
    END IF;
    SELECT jsonb_agg(r ORDER BY r.slot,r.ref,r.seat_no) INTO after_rows
    FROM (
        SELECT ref,slot,state,payment_state,matched,seat_no,reason
        FROM club.finance_journal(1,1,lo,hi)
    ) r;
    IF before_rows IS DISTINCT FROM after_rows THEN RAISE EXCEPTION 'Journal changed report rows'; END IF;
END $compare$;
RESET ROLE;
