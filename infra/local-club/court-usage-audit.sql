-- Aggregate evidence on the private, stopped synthetic copy only. No raw
-- receipt, game, person or price may appear in the single-user output.
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog,pg_temp;
SET LOCAL statement_timeout = '15s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL club.tenant = '1';
SET LOCAL club.venue = '1';
SET LOCAL club.actor = 'owner';
DO $verify$
BEGIN
    IF current_setting('server_version_num')::int / 10000 <> 18
       OR current_setting('transaction_read_only') <> 'on'
       OR NOT EXISTS (SELECT FROM club.installation WHERE singleton AND format=@format@ AND id='@installation@')
       OR club.allowed(1,1) IS NOT TRUE
    THEN RAISE EXCEPTION 'Unsupported LocalClub source'; END IF;
END $verify$;

WITH bounds AS (
    SELECT DATE '@start@'::timestamp AT TIME ZONE 'Asia/Novosibirsk' AS lo,
           (DATE '@start@' + @days@)::timestamp AT TIME ZONE 'Asia/Novosibirsk' AS hi
), entries AS MATERIALIZED (
    SELECT e.id,e.number,e.customer,e.version,e.starts,e.ends,e.court,e.coach,e.status,
           (e.starts AT TIME ZONE 'Asia/Novosibirsk')::date AS play_date
    FROM club.entry e CROSS JOIN bounds b
    WHERE e.tenant=1 AND e.venue=1 AND e.starts>=b.lo AND e.starts<b.hi
), expected AS (
    -- Unlike a released game, a removed maintenance block is not a cancellation.
    SELECT play_date,court AS court_no,
           count(*) FILTER (WHERE status='confirmed') + count(*) FILTER (WHERE status='attended') AS booked,
           count(*) FILTER (WHERE status='attended') AS attended,
           count(*) FILTER (WHERE status='maintenance') AS maintenance,
           count(*) FILTER (WHERE status='cancelled' AND customer IN ('player','guest','openplay')) AS cancelled
    FROM entries GROUP BY play_date,court
), displayed AS (
    SELECT h.play_date,h.court_no,count(*) AS copies,min(h.booked) AS booked,min(h.attended) AS attended,
           min(h.maintenance) AS maintenance,min(h.cancelled) AS cancelled
    FROM bounds b CROSS JOIN LATERAL club.court_hours(1,1,b.lo,b.hi) h
    GROUP BY h.play_date,h.court_no
), differences AS (
    SELECT count(*) AS cells
    FROM expected e FULL JOIN displayed d USING(play_date,court_no)
    WHERE d.copies IS DISTINCT FROM 1 OR e.court_no IS NULL
       OR (e.booked,e.attended,e.maintenance,e.cancelled)
          IS DISTINCT FROM (d.booked,d.attended,d.maintenance,d.cancelled)
), bookings AS (
    -- Receipt versions are unique per entry. Only the last snapshot should
    -- agree with today's court and time after a move.
    SELECT e.id
    FROM entries e CROSS JOIN LATERAL (
        SELECT count(*) AS events,min(version) AS first_version,max(version) AS last_version,
               bool_or(r.action=CASE WHEN e.customer='admin' THEN 'repair' ELSE 'book' END)
                   FILTER (WHERE r.version=1) AS opened,
               bool_or(r.snapshot @> jsonb_build_object('tenant',1,'venue',1,'id',e.id,'number',e.number,
                        'court',e.court,'version',e.version,'status',e.status,'customer',e.customer)
                   AND (r.snapshot->>'starts')::timestamptz=e.starts AND (r.snapshot->>'ends')::timestamptz=e.ends
                   AND CASE e.status WHEN 'cancelled' THEN r.action='cancel'
                        WHEN 'attended' THEN r.action='attend' WHEN 'maintenance' THEN r.action='repair'
                        WHEN 'confirmed' THEN r.action IN ('book','move','pay') ELSE false END)
                   FILTER (WHERE r.version=e.version) AS current_slot
        FROM club.receipt r WHERE r.tenant=1 AND r.venue=1 AND r.entry_id=e.id
    ) proof
    WHERE e.customer<>'openplay' AND (proof.events=e.version AND proof.first_version=1
           AND proof.last_version=e.version AND proof.opened AND proof.current_slot) IS NOT TRUE
), games AS (
    -- A game reserves one court, regardless of seats. A worker can advance
    -- revision without a command. Do not equate log count with game revision.
    SELECT g.id,g.starts,g.court,g.coach,g.roster->>'Phase' AS phase,
           (g.roster->>'Starts')::timestamptz AS roster_slot,g.revision
    FROM club.game g CROSS JOIN bounds b
    WHERE g.tenant=1 AND g.venue=1 AND g.starts>=b.lo AND g.starts<b.hi
), bad_games AS (
    SELECT count(*) AS games
    FROM (SELECT * FROM entries WHERE customer='openplay') e FULL JOIN games g USING(id)
    CROSS JOIN LATERAL (
        SELECT count(*) FILTER (WHERE action='create' AND revision=1 AND actor='admin') AS created,
               count(*) FILTER (WHERE action='cancel') AS cancelled,
               max(revision) AS latest
        FROM club.play_log l WHERE l.tenant=1 AND l.venue=1 AND l.game_id=g.id
    ) proof
    WHERE (e.starts=g.starts AND e.court=g.court AND e.coach=g.coach AND g.roster_slot=g.starts
        AND proof.created=1 AND proof.latest<=g.revision
        AND ((e.status='confirmed' AND e.version=1 AND g.phase IN ('open','running','decision','started')
              AND proof.cancelled=0)
          OR (e.status='cancelled' AND e.version=2 AND g.phase='cancelled' AND proof.cancelled=1))) IS NOT TRUE
)
SELECT concat_ws('|','@start@',@days@,count(*),
           count(*) FILTER (WHERE status IN ('confirmed','attended')),
           count(*) FILTER (WHERE status='attended'),
           count(*) FILTER (WHERE status='maintenance'),
           count(*) FILTER (WHERE status='cancelled' AND customer<>'admin'),
           count(*) FILTER (WHERE status='cancelled' AND customer='admin'),
           count(*) FILTER (WHERE customer='openplay'),
           (SELECT count(*) FROM bookings),(SELECT games FROM bad_games),(SELECT cells FROM differences))
       AS migo_usage_counts
FROM entries;
COMMIT;
SELECT 'ok' AS migo_usage_complete;
