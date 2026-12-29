-- Only on the stopped scratch copy, after complete owner totals are installed.
-- No stored SQL is reused. Each body below comes from the packaged play.sql.
DO $seats$
DECLARE
    rules int;
    names constant text[] := ARRAY['seat_review_rows','seat_journal_rows','seat_page_rows','seat_period_rows'];
    first_slot constant timestamptz := date_trunc('day',now(),'Asia/Novosibirsk');
    until_slot constant timestamptz := first_slot + interval '168 hours';
    shape jsonb;
    family jsonb;
    metadata jsonb;
    item record;
    variant record;
    installed text;
    query text;
    previous bytea;
    digest bytea;
    row_bytes bytea;
    changed int := 0;
BEGIN
-- include report-source.sql

    IF (SELECT count(*) FROM pg_roles WHERE rolname IN ('club_reports','club_payments','club_runtime')
        AND rolcanlogin=(rolname='club_runtime') AND NOT rolsuper AND NOT rolbypassrls)<>3
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid IN (m.roleid,m.member)
                  WHERE r.rolname IN ('club_reports','club_payments','club_runtime'))
       OR (SELECT count(*) FROM pg_proc WHERE oid IN (
               to_regprocedure('club.complete_review(int,int,timestamptz,timestamptz)'),
               to_regprocedure('club.finance_page(int,int,timestamptz,timestamptz,bigint,bigint,boolean)'))
             AND proowner='club_reports'::regrole AND prosecdef AND provolatile='s'
             AND proconfig=ARRAY['search_path=pg_catalog, club']
             AND proacl::text='{club_reports=X/club_reports,club_runtime=X/club_reports}')<>2
    THEN RAISE EXCEPTION 'Expected earlier seat reports'; END IF;

    SELECT jsonb_object_agg(proname,pronargs),jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY oid)
    INTO shape,metadata FROM pg_proc p
    WHERE pronamespace='club'::regnamespace AND proname=ANY(names);
    family := shape-'seat_journal_rows';
    IF shape IS NULL OR jsonb_array_length(metadata)<>(SELECT count(*) FROM jsonb_object_keys(shape))
       OR (shape ? 'seat_journal_rows' AND (shape->>'seat_review_rows'<>'4' OR shape->>'seat_journal_rows'<>'4'))
       OR family NOT IN ('{"seat_review_rows":7}'::jsonb,
                         '{"seat_review_rows":6,"seat_period_rows":7}'::jsonb,
                         '{"seat_review_rows":4,"seat_page_rows":7}'::jsonb,
                         '{"seat_review_rows":4,"seat_page_rows":6,"seat_period_rows":7}'::jsonb)
    THEN RAISE EXCEPTION 'Expected earlier seat reports'; END IF;

    SET LOCAL club.tenant='1';
    SET LOCAL club.venue='1';
    FOR item IN
        SELECT p.oid,p.proname,p.pronargs,encode(sha256(convert_to(
            replace(p.prosrc,chr(13)||chr(10),chr(10)),'UTF8')),'hex') AS fingerprint,
            proowner='club_reports'::regrole AND prokind='f' AND NOT prosecdef AND provolatile='s'
            AND NOT proisstrict AND NOT proleakproof AND proparallel='u'
            AND prolang=(SELECT oid FROM pg_language WHERE lanname='sql')
            AND proconfig=ARRAY['search_path=pg_catalog, club']
            AND proacl::text='{club_reports=X/club_reports}'
            AND pronargdefaults=pronargs-4
            AND pg_get_expr(proargdefaults,0) IS NOT DISTINCT FROM
                CASE pronargs WHEN 6 THEN '0, 0' WHEN 7 THEN '0, 0, false' END
            AND oidvectortypes(proargtypes)='integer, integer, timestamp with time zone, timestamp with time zone' ||
                CASE pronargs WHEN 4 THEN '' WHEN 6 THEN ', bigint, bigint' ELSE ', bigint, bigint, boolean' END AS valid
        FROM pg_proc p WHERE pronamespace='club'::regnamespace AND proname=ANY(names) ORDER BY proname
    LOOP
        SELECT * INTO variant FROM (VALUES
-- include seat-variants.sql
        ) AS trusted(arity,prior,updated,definition)
        WHERE arity=item.pronargs AND item.fingerprint IN (prior,updated);
        IF NOT FOUND OR item.valid IS NOT TRUE
           OR (item.proname='seat_journal_rows' AND position('item_key uuid' in variant.definition)=0)
        THEN RAISE EXCEPTION 'Expected earlier seat reports'; END IF;
        IF item.fingerprint=variant.updated THEN CONTINUE; END IF;

        -- The uncapped call covers the whole club week. Earlier signatures
        -- retain their exact 501-row lookahead and historical seat positions.
        query := format('SELECT convert_to(to_jsonb(r)::text,''UTF8'') FROM club.%I(1,1,$1,$2%s) r
                         ORDER BY r.slot,r.ref,r.seat_no',item.proname,
                        CASE WHEN item.pronargs=7 THEN ',0,0,true' ELSE '' END);
        FOR pass IN 1..2 LOOP
            IF pass=2 THEN
                EXECUTE format('CREATE OR REPLACE FUNCTION club.%I(',item.proname) || variant.definition;
                SELECT encode(sha256(convert_to(prosrc,'UTF8')),'hex') INTO installed FROM pg_proc WHERE oid=item.oid;
                IF installed IS DISTINCT FROM variant.updated THEN RAISE EXCEPTION 'Seat definition changed'; END IF;
            END IF;
            SET LOCAL ROLE club_reports;
            PERFORM set_config('club.actor',CASE WHEN item.pronargs=7 THEN 'owner' ELSE 'finance' END,true);
            digest := sha256(''::bytea);
            FOR row_bytes IN EXECUTE query USING first_slot,until_slot LOOP
                digest := sha256(digest || row_bytes);
            END LOOP;
            RESET ROLE;
            IF pass=2 AND digest IS DISTINCT FROM previous THEN RAISE EXCEPTION 'Seat rows changed'; END IF;
            previous := digest;
        END LOOP;
        changed := changed+1;
    END LOOP;
    IF changed=0 THEN RAISE EXCEPTION 'Expected earlier seat reports'; END IF;
    IF metadata IS DISTINCT FROM (SELECT jsonb_agg(to_jsonb(p)-'prosrc' ORDER BY oid)
        FROM pg_proc p WHERE pronamespace='club'::regnamespace AND proname=ANY(names))
    THEN RAISE EXCEPTION 'Seat report metadata changed'; END IF;
END $seats$;
