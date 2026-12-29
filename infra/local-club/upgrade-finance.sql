-- The standalone upgrade only accepts the first two pairs. Resolve the
-- signatures, stored bodies and grants before replacing either function.
DO $source$
DECLARE
    report oid := to_regprocedure('club.reconciliation(int,int,timestamptz,timestamptz)');
    refunds oid := to_regprocedure('club.simulate_refunds(int,int)');
    bodies text[];
    metadata jsonb;
BEGIN
    SELECT array_agg(encode(sha256(convert_to(replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex')
                     ORDER BY f.position),
           jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY p.oid)
      INTO bodies,metadata
      FROM (VALUES (1,report,'club_reports','club_runtime','s'),
                   (2,refunds,'club_simulator','club_dispatch','v')) AS f(position,fn,owner_name,caller,volatility)
      JOIN pg_proc p ON p.oid=f.fn
      JOIN pg_roles r ON r.oid=p.proowner AND r.rolname=f.owner_name
      JOIN pg_roles c ON c.rolname=f.caller
      WHERE p.prokind='f' AND p.prosecdef AND p.provolatile::text=f.volatility
        AND p.proconfig=ARRAY['search_path=pg_catalog, club']
        AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
        AND p.proparallel='u' AND NOT p.proisstrict AND NOT p.proleakproof
        AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcanlogin
        AND NOT c.rolsuper AND NOT c.rolbypassrls AND c.rolcanlogin
        AND cardinality(p.proacl)=2
        AND (SELECT count(DISTINCT a.grantee) FROM aclexplode(p.proacl) a
             WHERE a.grantee IN (r.oid,c.oid) AND a.grantor=r.oid
               AND a.privilege_type='EXECUTE' AND NOT a.is_grantable)=2;
    IF bodies IS NULL OR (bodies NOT IN (
           -- 58d9598, before the payment origin check
           ARRAY['d5d2f4cd1dc69cfa1849baa3272c98a800e95aa5e83dd1cba1fb94dab7669912',
                 'b5cd0b07981e8d7f85e5120850de6bfa4948082d867b73b5b838611e15d27b03'],
           -- c3f8b22, before the bounded receipt and order lookups
           ARRAY['a01c66bb3f43ebb437639c4ce6a6b49ee8f4ec71cf3ffa08eccedc37bd6b5798',
                 'dfbd5165484d21015b72432a4405208345a6e241d14c294db218aefdc919e7e9'])
       AND NOT (@legacy@ AND bodies IN (
           -- f33c989..c808095 before and after the finance-only update
           ARRAY['a58f2253f2c6228fb7e0add1ac5e8f070fc7ac9a20d4af2160cfc8f89655bc37',
                 'dfbd5165484d21015b72432a4405208345a6e241d14c294db218aefdc919e7e9'],
           ARRAY['a58f2253f2c6228fb7e0add1ac5e8f070fc7ac9a20d4af2160cfc8f89655bc37',
                 '7b6f0eefbc476122599807e46b9ca5ce7f04938d7df8d31d6f55966e8e14ebc5'],
           -- The current standalone --finance result is also a valid source.
           ARRAY['f7c2c868a8d8a4e4de5c510d553a16214689e7805d8cbae69770dc9421c5c781',
                 '7b6f0eefbc476122599807e46b9ca5ce7f04938d7df8d31d6f55966e8e14ebc5'])))
       OR (SELECT count(*) FROM pg_class WHERE relnamespace='club'::regnamespace
           AND relname IN ('entry','receipt','refund_ack','payment_order','payment_event','game',
                           'game_refund','game_refund_ack','play_log','access',
                           'payment_issue','refund_part','refund_event')
           AND relkind='r' AND relrowsecurity AND relforcerowsecurity) <> 13
       -- LIMIT 1 in the new report depends on both unique lookups.
       OR (SELECT count(*) FROM pg_index i
           WHERE i.indisunique AND i.indisvalid AND i.indisready AND i.indimmediate
             AND pg_get_indexdef(i.indexrelid) IN (
                'CREATE UNIQUE INDEX payment_order_tenant_venue_kind_entry_id_item_id_key ON club.payment_order USING btree (tenant, venue, kind, entry_id, item_id)',
                'CREATE UNIQUE INDEX one_confirmed_payment ON club.payment_event USING btree (tenant, venue, order_id) WHERE ((outcome = ''confirmed''::text) AND (decision = ''applied''::text))')
             AND i.indrelid IN ('club.payment_order'::regclass,'club.payment_event'::regclass)) <> 2
       OR NOT EXISTS (SELECT FROM pg_class WHERE oid=to_regclass('club.payment_evidence')
                      AND relkind='v' AND 'security_barrier=true'=ANY(reloptions))
    THEN RAISE EXCEPTION 'Expected earlier finance pair'; END IF;
    PERFORM set_config('club.previous_finance',metadata::text,true);
END $source$;

-- include reconciliation.sql
-- include simulate_refunds.sql

DO $result$
DECLARE
    report oid := 'club.reconciliation(int,int,timestamptz,timestamptz)'::regprocedure;
    refunds oid := 'club.simulate_refunds(int,int)'::regprocedure;
    metadata jsonb;
    bodies text[];
BEGIN
    SELECT jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY p.oid),
           array_agg(encode(sha256(convert_to(p.prosrc,'UTF8')),'hex') ORDER BY p.oid=refunds)
      INTO metadata,bodies
      FROM pg_proc p WHERE p.oid IN (report,refunds);
    IF metadata IS DISTINCT FROM current_setting('club.previous_finance')::jsonb
       OR bodies IS DISTINCT FROM ARRAY['@reconciliation@','@simulate_refunds@']
    THEN RAISE EXCEPTION 'Finance projection mismatch'; END IF;
END $result$;
