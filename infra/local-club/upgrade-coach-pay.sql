-- Offline only, inside upgrade.sql. Never infer a historical split from the
-- current tariff. Legacy builds with tariff_log had a fixed 09/17/21 baseline.
DO $source$
BEGIN
    IF to_regclass('club.coach_policy') IS NOT NULL OR to_regclass('club.coach_accrual') IS NOT NULL
       OR to_regrole('club_coach_basis') IS NOT NULL
       OR to_regclass('club.payment_evidence') IS NULL OR to_regclass('club.tariff_log') IS NULL
       OR NOT EXISTS (SELECT FROM club.tariff_log)
    THEN RAISE EXCEPTION 'Expected pre-accrual LocalClub with tariff history'; END IF;
    IF EXISTS (
        SELECT FROM club.entry e
        LEFT JOIN LATERAL (
            SELECT r.version,r.snapshot,r.tariff_revision FROM club.receipt r
            WHERE (r.tenant,r.venue,r.entry_id)=(e.tenant,e.venue,e.id) AND r.action IN ('book','move')
                AND r.version<=e.version ORDER BY r.version DESC LIMIT 1
        ) q ON true
        LEFT JOIN club.receipt last_event ON (last_event.tenant,last_event.venue,last_event.entry_id,last_event.version)
            =(e.tenant,e.venue,e.id,e.version)
        LEFT JOIN club.tariff_log t ON (t.tenant,t.venue,t.revision)=(e.tenant,e.venue,q.tariff_revision)
        CROSS JOIN LATERAL (SELECT e.starts AT TIME ZONE 'Asia/Novosibirsk' AS local_time) clock
        LEFT JOIN LATERAL (
            SELECT count(*) AS matches,
                min((b->>'Price')::bigint+(b->>'Coach')::bigint) AS total
            FROM jsonb_array_elements(t.rules) rule
            CROSS JOIN LATERAL (SELECT rule->'Band' AS b) band
            WHERE (b->>'Court')::int IN (0,e.court)
                AND local_time::date BETWEEN (b->>'From')::date AND (b->>'Through')::date
                AND extract(hour FROM local_time)>=(b->>'Start')::int
                AND extract(hour FROM local_time)<(b->>'End')::int
                AND b->'Days' @> to_jsonb(extract(isodow FROM local_time)::int)
        ) rate ON true
        WHERE e.customer IN ('player','guest') AND e.coach AND (
            e.coach_id IS NULL OR e.coach_id<=0 OR t.revision IS NULL OR rate.matches>1
            -- The accepted quote may predate payment or attendance. Match each
            -- snapshot to its own receipt, as club.coach_lessons does at runtime.
            OR (q.snapshot @> jsonb_build_object('id',e.id,'version',q.version,'price',e.price,
                'court',e.court,'coach',true,'coach_id',e.coach_id)) IS NOT TRUE
            OR (q.snapshot->>'starts')::timestamptz IS DISTINCT FROM e.starts
            OR (last_event.snapshot @> jsonb_build_object('id',e.id,'version',e.version,
                'payment',e.payment,'status',e.status,'tenant',e.tenant,'venue',e.venue,
                'number',e.number,'customer',e.customer,'price',e.price,'provider',e.provider)) IS NOT TRUE
            OR (CASE e.status WHEN 'attended' THEN last_event.action='attend'
                WHEN 'cancelled' THEN last_event.action='cancel'
                ELSE last_event.action IN ('book','move','pay') END) IS NOT TRUE
            OR e.price IS DISTINCT FROM CASE WHEN rate.matches=1 THEN rate.total
                WHEN extract(hour FROM local_time)<17 THEN 120000+80000 ELSE 180000+80000 END)
    ) THEN RAISE EXCEPTION 'Missing or inconsistent historical coach quote'; END IF;
END $source$;

-- include coach-pay.sql
REVOKE ALL ON FUNCTION club.coach_lessons(int,int,timestamptz) FROM PUBLIC;

DO $check$
BEGIN
    IF EXISTS (SELECT FROM club.coach_policy) OR EXISTS (SELECT FROM club.coach_accrual)
       OR EXISTS (SELECT FROM club.tariff_log WHERE (base_day,base_evening,evening_from,base_coach)
                  IS DISTINCT FROM (120000::bigint,180000::bigint,17,80000::bigint))
       OR NOT has_function_privilege('club_runtime','club.coach_lessons(int,int,timestamptz)','EXECUTE')
    THEN RAISE EXCEPTION 'Coach setup failed'; END IF;
END $check$;
