-- upgrade.sql verifies the installation. Keep old queue, inbox and delivery
-- rows exactly as stored, including evidence of any mismatch.
DO $source$
BEGIN
    IF to_regclass('club.d2_account') IS NULL
       OR (SELECT count(*) FROM pg_class WHERE relnamespace='club'::regnamespace
           AND relname IN ('outbox','inbox','channel_plan','delivery') AND relkind='r'
           AND relrowsecurity AND relforcerowsecurity)<>4
       OR NOT EXISTS (SELECT FROM pg_roles WHERE rolname='club_channels'
           AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)
       OR EXISTS (SELECT FROM pg_auth_members WHERE 'club_channels'::regrole IN (roleid,member))
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='check_inbox_delivery')
       OR EXISTS (SELECT FROM pg_policy WHERE polrelid='club.outbox'::regclass AND polname='matching_channel_input')
       OR EXISTS (SELECT FROM pg_trigger WHERE tgrelid='club.outbox'::regclass AND tgname='inbox_delivery_match')
       OR (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='simulate_channels')<>1
       OR NOT EXISTS (SELECT FROM pg_proc p WHERE p.oid=to_regprocedure('club.simulate_channels(int,int)')
           AND p.proowner='club_channels'::regrole AND p.prosecdef AND p.provolatile='v'
           AND NOT p.proisstrict AND NOT p.proleakproof AND p.prorettype='int'::regtype
           AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
               ='99df26a1668bda22bb394b6058308a0004292619611787a0c9f9dc5a169906c5')
    THEN RAISE EXCEPTION 'Expected earlier inbox delivery'; END IF;

    IF NOT has_table_privilege('club_channels','club.inbox','SELECT')
       OR NOT has_table_privilege('club_dispatch','club.inbox','INSERT')
       OR has_any_column_privilege('club_dispatch','club.inbox','SELECT,UPDATE')
       OR has_any_column_privilege('club_runtime','club.outbox','SELECT,INSERT,UPDATE')
       OR has_any_column_privilege('club_runtime','club.inbox','INSERT,UPDATE')
       OR has_any_column_privilege('club_channels','club.inbox','INSERT,UPDATE')
       OR has_any_column_privilege('club_channels','club.outbox','INSERT,UPDATE')
       OR EXISTS (SELECT FROM pg_attribute a WHERE a.attrelid='club.outbox'::regclass
           AND a.attnum>0 AND NOT a.attisdropped AND has_column_privilege('club_channels',a.attrelid,a.attnum,'SELECT')
              <> (a.attname IN ('tenant','venue','id','recipient','owner_revision','recipient_revision')))
       OR NOT has_function_privilege('club_dispatch','club.simulate_channels(int,int)','EXECUTE')
       OR has_function_privilege('club_runtime','club.simulate_channels(int,int)','EXECUTE')
       OR NOT has_function_privilege('club_channels','club.delivery_version(int,int,text)','EXECUTE')
       OR (SELECT count(*) FROM pg_policy WHERE polpermissive AND polcmd='r'
              AND polroles=ARRAY['club_channels'::regrole::oid]
              AND (polrelid,polname) IN (('club.outbox'::regclass,'channel_versions'),
                                        ('club.inbox'::regclass,'channel_input')))<>2
    THEN RAISE EXCEPTION 'Expected earlier inbox delivery'; END IF;
END $source$;

-- include simulator.sql
-- include inbox-match.sql

DO $finish_match$
BEGIN
    IF has_function_privilege('club_dispatch','club.check_inbox_delivery()','EXECUTE')
       OR has_function_privilege('club_runtime','club.check_inbox_delivery()','EXECUTE')
       OR NOT has_function_privilege('club_dispatch','club.simulate_channels(int,int)','EXECUTE')
       OR has_any_column_privilege('club_dispatch','club.inbox','SELECT,UPDATE')
    THEN RAISE EXCEPTION 'Unexpected inbox delivery privileges'; END IF;
END $finish_match$;
