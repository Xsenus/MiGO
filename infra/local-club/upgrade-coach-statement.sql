-- The old projection shipped both as an embedded resource and via --coach-pay.
-- Accept either line ending, but never silently overwrite an unknown function.
DO $source$
DECLARE
    fn oid := to_regprocedure('club.coach_lessons(int,int,timestamptz)');
BEGIN
    IF (SELECT count(*) FROM pg_class
        WHERE oid IN (to_regclass('club.coach_policy'),to_regclass('club.coach_accrual'))
          AND relkind='r' AND relrowsecurity AND relforcerowsecurity) <> 2
       OR NOT EXISTS (
           SELECT FROM pg_proc p JOIN pg_roles r ON r.oid=p.proowner
           WHERE p.oid=fn AND p.prosecdef AND p.provolatile='v'
             AND p.proconfig=ARRAY['search_path=pg_catalog, club']
             AND r.rolname='club_coach_basis' AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcanlogin
             AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
             AND p.proparallel='u' AND NOT p.proisstrict AND NOT p.proleakproof
             AND EXISTS (SELECT FROM aclexplode(p.proacl) a
                         WHERE a.grantee='club_runtime'::regrole AND NOT a.is_grantable)
             AND NOT EXISTS (SELECT FROM aclexplode(p.proacl) a
                             WHERE a.grantee NOT IN (p.proowner,'club_runtime'::regrole::oid)
                                OR a.grantee='club_runtime'::regrole AND a.is_grantable)
             AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                 ='428270aaec971cb12153d69cb2a892a3411e007024a0bac3e74fd7974c83a35e')
    THEN RAISE EXCEPTION 'Expected earlier coach projection'; END IF;
    PERFORM set_config('club.previous_projection',fn::text,true);
    PERFORM set_config('club.previous_acl',(SELECT proacl::text FROM pg_proc WHERE oid=fn),true);
END $source$;

-- include coach-lessons.sql

DO $result$
BEGIN
    IF NOT EXISTS (
        SELECT FROM pg_proc p
        WHERE p.oid='club.coach_lessons(int,int,timestamptz)'::regprocedure
          AND p.oid=current_setting('club.previous_projection')::oid
          AND p.proacl::text=current_setting('club.previous_acl')
          AND p.proowner='club_coach_basis'::regrole AND p.prosecdef AND p.provolatile='v'
          AND p.proconfig=ARRAY['search_path=pg_catalog, club']
          AND encode(sha256(convert_to(p.prosrc,'UTF8')),'hex')='@projection@')
    THEN RAISE EXCEPTION 'Coach projection mismatch'; END IF;
END $result$;
