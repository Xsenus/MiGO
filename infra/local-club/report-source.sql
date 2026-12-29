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

-- include report-versions.sql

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
