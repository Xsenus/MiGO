-- Только учебная проверка минутной точности, не алгоритм продуктового resolver.
BEGIN READ ONLY;
SET LOCAL migo.tenant_id = :'club';
SET LOCAL TIME ZONE 'Pacific/Honolulu';

WITH zone AS (
    SELECT timezone_name AS name
    FROM migo_catalog.venue
    WHERE tenant_id = :'club'::uuid AND id = :'venue'::uuid
), days AS (
    SELECT day, day::timestamp AT TIME ZONE name AS starts,
                (day + 1)::timestamp AT TIME ZONE name AS ends
    FROM json_to_recordset(:'day_inputs'::json) AS input(day date)
    CROSS JOIN zone
), day_results AS (
    SELECT day, starts, ends, tstzrange(starts, ends, '[)') AS during FROM days
), walls AS (
    SELECT probe, wall, offset_minutes
    FROM json_to_recordset(:'wall_inputs'::json) AS input(probe text, wall timestamp, offset_minutes integer)
), candidates AS (
    -- PostgreSQL при прямом local AT TIME ZONE может выбрать offset сам. Вместо этого
    -- берём только те UTC-кандидаты, которые точно возвращаются в исходную локальную минуту.
    SELECT w.probe, candidate AS utc,
           (EXTRACT(epoch FROM ((candidate AT TIME ZONE z.name) - (candidate AT TIME ZONE 'UTC'))) / 60)::integer AS actual_offset
    FROM walls w CROSS JOIN zone z
    CROSS JOIN LATERAL generate_series(
        (w.wall AT TIME ZONE 'UTC') - interval '14 hours',
        (w.wall AT TIME ZONE 'UTC') + interval '14 hours',
        interval '1 minute'
    ) AS g(candidate)
    WHERE candidate AT TIME ZONE z.name = w.wall
), wall_results AS (
    SELECT w.probe,
           coalesce(array_agg(c.actual_offset ORDER BY c.actual_offset) FILTER (WHERE c.utc IS NOT NULL), '{}') AS offsets,
           CASE
               WHEN w.offset_minutes IS NULL AND count(c.utc) = 1 THEN min(c.utc)
               WHEN w.offset_minutes IS NOT NULL THEN min(c.utc) FILTER (WHERE c.actual_offset = w.offset_minutes)
           END AS resolved
    FROM walls w LEFT JOIN candidates c USING (probe)
    GROUP BY w.probe, w.offset_minutes
)
SELECT json_build_object(
    'zone', (SELECT name FROM zone),
    'days', coalesce((SELECT json_object_agg(day::text, json_build_object(
        'start', to_char(starts AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"'),
        'end', to_char(ends AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"'),
        'minutes', (EXTRACT(epoch FROM (ends - starts)) / 60)::integer,
        'edges', during @> starts
                 AND during @> (ends - interval '1 microsecond')
                 AND NOT (during @> (starts - interval '1 microsecond'))
                 AND NOT (during @> ends)
    )) FROM day_results), '{}'),
    'wall', coalesce((SELECT json_object_agg(probe, json_build_object('offsets', offsets,
        'utc', to_char(resolved AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS"Z"')
    )) FROM wall_results), '{}')
);
ROLLBACK;
