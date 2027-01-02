-- Stopped, trusted LocalClub 3/5 copies only. No changes to cards, bookings or audit rows.
DO $source$
DECLARE
    helpers int;
BEGIN
    SELECT count(*) INTO helpers FROM pg_proc WHERE pronamespace='club'::regnamespace
        AND proname IN ('card_events','card_visits','customer_history');
    IF to_regclass('club.d2_account') IS NULL
       OR NOT EXISTS (SELECT FROM pg_roles WHERE rolname='club_directory' AND NOT rolcanlogin
                      AND NOT rolsuper AND NOT rolbypassrls)
       OR EXISTS (SELECT FROM pg_auth_members WHERE 'club_directory'::regrole IN (roleid,member))
       OR (SELECT count(*) FROM pg_class WHERE relnamespace='club'::regnamespace
           AND relname IN ('access','profile_event','entry','game') AND relkind='r'
           AND relowner=current_user::regrole AND relrowsecurity AND relforcerowsecurity)<>4
       OR (SELECT count(*) FROM pg_policy WHERE polroles=ARRAY['club_directory'::regrole::oid]
           AND polpermissive AND (polrelid,polname,polcmd) IN (
             ('club.access'::regclass,'directory_read','r'),('club.profile_event'::regclass,'directory_audit','*'),
             ('club.entry'::regclass,'directory_visits','r'),('club.game'::regclass,'directory_seats','r')))<>4
       OR NOT has_table_privilege('club_directory','club.access','SELECT')
       OR NOT has_table_privilege('club_directory','club.profile_event','SELECT')
       OR has_any_column_privilege('club_runtime','club.profile_event','SELECT,INSERT,UPDATE')
       OR has_table_privilege('club_runtime','club.profile_event','DELETE,TRUNCATE')
       OR EXISTS (SELECT FROM unnest(ARRAY['tenant','venue','id','number','starts','ends','customer','coach','court','status']) col
                  WHERE NOT has_column_privilege('club_directory','club.entry',col,'SELECT'))
       OR EXISTS (SELECT FROM unnest(ARRAY['tenant','venue','id','starts','roster']) col
                  WHERE NOT has_column_privilege('club_directory','club.game',col,'SELECT'))
       OR NOT has_function_privilege('club_directory','club.actor()','EXECUTE')
       OR NOT has_function_privilege('club_directory','club.allowed(int,int)','EXECUTE')
       OR NOT has_function_privilege('club_directory','club.staff_id()','EXECUTE')
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='card_outcome')
       OR helpers NOT IN (0,3)
       OR (SELECT count(*) FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='directory_items')<>1
       OR NOT EXISTS (SELECT FROM pg_proc p WHERE p.oid=to_regprocedure('club.directory_items(int,int)')
           AND p.proowner='club_directory'::regrole AND p.prosecdef AND p.provolatile='s' AND p.proretset
           AND p.prorettype='record'::regtype AND NOT p.proisstrict AND NOT p.proleakproof
           AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
           AND p.proconfig=ARRAY['search_path=pg_catalog, club']
           AND has_function_privilege('club_runtime',p.oid,'EXECUTE')
           AND NOT EXISTS (SELECT FROM aclexplode(p.proacl) a
                           WHERE a.grantee NOT IN (p.proowner,'club_runtime'::regrole) OR a.is_grantable)
           AND (helpers=3 OR encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
               ='e67ea7419bfdcf7cd9caa601b77489fc67f0cc1eada41a3d8ede045f4d74be3d'))
       OR helpers=3 AND (SELECT count(*) FROM pg_proc p JOIN (VALUES
            @prior_readers@
           ) known(fn,body) ON p.oid=known.fn
           WHERE p.proowner='club_directory'::regrole AND p.provolatile='s' AND NOT p.proleakproof
             AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
             AND p.proconfig=ARRAY['search_path=pg_catalog, club']
             AND p.prosecdef=(p.proname IN ('customer_history','directory_items'))
             AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=p.prosecdef
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=known.body)<>4
    THEN RAISE EXCEPTION 'Expected earlier customer directory'; END IF;

    -- A new card starts active at revision one. Each subsequent revision changes its state.
    IF EXISTS (
        SELECT FROM club.access a LEFT JOIN club.profile_event e
          ON (e.tenant,e.venue,e.subject)=(a.tenant,a.venue,a.actor)
        WHERE a.actor IN ('player','guest')
        GROUP BY a.tenant,a.venue,a.actor,a.card_version,a.archived
        HAVING count(e.revision)<>a.card_version-1 OR a.archived<>(a.card_version%2=0)
          OR bool_or(e.revision<2 OR e.revision>a.card_version OR e.archived<>(e.revision%2=0)
                     OR e.actor NOT IN ('admin','owner') OR e.archived AND e.reason NOT IN ('request','inactive')
                     OR NOT e.archived AND e.reason<>'restore'))
    THEN RAISE EXCEPTION 'Inconsistent customer history'; END IF;
END $source$;

-- include directory-readers.sql

DO $finish_directory$
BEGIN
    IF (SELECT count(*) FROM pg_proc p WHERE p.pronamespace='club'::regnamespace
          AND p.proname IN ('card_events','card_visits','customer_history','directory_items','card_outcome')
          AND p.proowner='club_directory'::regrole AND p.proconfig=ARRAY['search_path=pg_catalog, club']
          AND p.prosecdef=(p.proname IN ('customer_history','directory_items','card_outcome'))
          AND has_function_privilege('club_runtime',p.oid,'EXECUTE')=p.prosecdef
          AND NOT EXISTS (SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
                          WHERE a.is_grantable OR a.grantee<>p.proowner AND
                                (a.grantee<>'club_runtime'::regrole OR NOT p.prosecdef)))<>5
    THEN RAISE EXCEPTION 'Unexpected customer history privileges'; END IF;
END $finish_directory$;
