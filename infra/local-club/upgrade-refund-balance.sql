-- Only a stopped, private copy. These are the three bodies in 0ef8f37.
-- Preserve their signatures, owners, OIDs and access lists.
DO $source$
DECLARE
    metadata jsonb;
BEGIN
    IF EXISTS (SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace AND proname='refund_ledger_ok')
       OR (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_payments','club_refund_probe','club_simulator')
           AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)<>3
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_payments','club_refund_probe','club_simulator'))
       OR (SELECT count(*) FROM pg_class c JOIN pg_policy p ON p.polrelid=c.oid
           WHERE c.relnamespace='club'::regnamespace AND c.relname IN
                 ('payment_order','payment_event','payment_issue','refund_part','refund_event')
             AND c.relkind='r' AND c.relowner=current_user::regrole AND c.relrowsecurity AND c.relforcerowsecurity
             AND p.polpermissive AND p.polcmd='*' AND p.polroles=ARRAY['club_payments'::regrole::oid]
             AND pg_get_expr(p.polqual,c.oid)='club.scoped(tenant, venue)'
             AND pg_get_expr(p.polwithcheck,c.oid)='club.scoped(tenant, venue)'
             AND has_table_privilege('club_payments',c.oid,'SELECT')
             AND NOT has_any_column_privilege('club_runtime',c.oid,'SELECT,INSERT,UPDATE')
             AND NOT EXISTS (SELECT FROM pg_policy q WHERE q.polrelid=c.oid AND q.oid<>p.oid))<>5
    THEN RAISE EXCEPTION 'Expected earlier refund ledger'; END IF;

    SELECT jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY p.oid) INTO metadata
    FROM (VALUES
        ('club.reserve_refund(int,int,uuid,uuid,bigint)','club_refund_probe',
         'a7bfa707d7d7eb2e334b256a179fad260a424a1229d881d0d51b3cd662aa8fdc'),
        ('club.resolve_refund(int,int,uuid,uuid,bigint,text,text,text,uuid,text,uuid,text)','club_refund_probe',
         'bd833f218af9bae4aad5c25d0716b19bc5b3d6b28b5ea8b3e231a8bc58b8297b'),
        ('club.lock_payment(int,int,text,uuid,uuid,text,uuid,int,text,bigint)','club_simulator',
         'b288935380b972c12a58843b889c80f359fc56e180288609410e4a312dc2e6e8')
    ) known(signature,caller,body)
    JOIN pg_proc p ON p.oid=to_regprocedure(known.signature)
    WHERE p.proowner='club_payments'::regrole AND p.prosecdef AND p.provolatile='v'
      AND NOT p.proisstrict AND NOT p.proleakproof AND p.proparallel='u'
      AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='plpgsql')
      AND p.proconfig=ARRAY['search_path=pg_catalog, club']
      AND cardinality(p.proacl)=2
      AND (SELECT count(DISTINCT a.grantee) FROM aclexplode(p.proacl) a
           WHERE a.grantee IN (p.proowner,known.caller::regrole) AND a.grantor=p.proowner
           AND a.privilege_type='EXECUTE' AND NOT a.is_grantable)=2
      AND encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')=known.body
      AND NOT EXISTS (SELECT FROM pg_proc q WHERE q.pronamespace=p.pronamespace
                      AND q.proname=p.proname AND q.oid<>p.oid);
    IF jsonb_array_length(metadata) IS DISTINCT FROM 3
    THEN RAISE EXCEPTION 'Expected earlier refund ledger'; END IF;

    EXECUTE $install$
-- include checked-refunds.sql
$install$;
    IF metadata IS DISTINCT FROM (
           SELECT jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY p.oid) FROM pg_proc p
           WHERE p.pronamespace='club'::regnamespace AND p.proname IN ('reserve_refund','resolve_refund','lock_payment'))
       OR NOT EXISTS (SELECT FROM pg_proc p WHERE p.oid=to_regprocedure('club.refund_ledger_ok(int,int,uuid,uuid)')
                      AND p.proowner='club_payments'::regrole AND NOT p.prosecdef AND p.provolatile='s'
                      AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                      AND NOT has_function_privilege('club_runtime',p.oid,'EXECUTE')
                      AND NOT has_function_privilege('club_refund_probe',p.oid,'EXECUTE')
                      AND NOT has_function_privilege('club_simulator',p.oid,'EXECUTE'))
    THEN RAISE EXCEPTION 'Unexpected refund metadata'; END IF;
END $source$;
