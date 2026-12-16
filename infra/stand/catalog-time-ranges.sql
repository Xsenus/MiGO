-- Учебное ограничение интервалов в собственном кластере, не миграция и не книга бронирований.
BEGIN;
SELECT 1 / CASE WHEN current_database() = 'migo_stand' AND session_user = 'migo_bootstrap'
    AND current_setting('migo.stand_run', true) = :'run'
    AND current_setting('listen_addresses') = '' AND inet_server_addr() IS NULL THEN 1 ELSE 0 END;
CREATE EXTENSION btree_gist WITH SCHEMA public;
CREATE TEMP TABLE pg_temp.migo_time_ranges (
    label text PRIMARY KEY,
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    resource_id uuid NOT NULL,
    during tstzrange NOT NULL,
    CONSTRAINT migo_time_half_open CHECK (
        NOT isempty(during) AND NOT lower_inf(during) AND NOT upper_inf(during)
        AND isfinite(lower(during)) AND isfinite(upper(during))
        AND lower_inc(during) AND NOT upper_inc(during)),
    CONSTRAINT migo_time_no_overlap EXCLUDE USING gist (tenant_id WITH =, resource_id WITH =, during WITH &&)
) ON COMMIT DROP;

-- Значения назначений заранее сверены с реальным каталогом под app LOGIN, отдельно для A и B.
INSERT INTO pg_temp.migo_time_ranges VALUES
  ('a1_before', :'club_a', :'site_a1', :'trainer',
    tstzrange(:'early'::timestamptz - interval '1 hour', :'early', '[)')),
  ('a1', :'club_a', :'site_a1', :'trainer', tstzrange(:'early', :'late', '[)')),
  ('a2', :'club_a', :'site_a2', :'trainer',
    tstzrange(:'late', :'late'::timestamptz + interval '1 hour', '[)')),
  ('a2_court', :'club_a', :'site_a2', :'court_a2',
    tstzrange(:'early', :'late'::timestamptz + interval '1 hour', '[)')),
  ('b1', :'club_b', :'site_a1', :'trainer',
    tstzrange(:'early', :'late'::timestamptz + interval '1 hour', '[)'));

DO $proof$
DECLARE
    fixture record;
    bad tstzrange;
    rejected_constraint text;
BEGIN
    -- Перекрытие целиком внутри A1. Второй пробный филиал сам принят только со смежным временем.
    FOR fixture IN SELECT * FROM pg_temp.migo_time_ranges WHERE label IN ('a1', 'a2') LOOP
        BEGIN
            INSERT INTO pg_temp.migo_time_ranges
            SELECT 'overlap_' || fixture.label, fixture.tenant_id, fixture.venue_id, fixture.resource_id,
                   tstzrange(lower(a1.during) + interval '15 minutes', upper(a1.during) - interval '15 minutes', '[)')
            FROM pg_temp.migo_time_ranges a1 WHERE a1.label = 'a1';
            RAISE EXCEPTION 'Настоящее пересечение неожиданно принято: %', fixture.label;
        EXCEPTION WHEN exclusion_violation THEN
            GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
            IF rejected_constraint IS DISTINCT FROM 'migo_time_no_overlap' THEN
                RAISE;
            END IF;
        END;
    END LOOP;

    FOREACH bad IN ARRAY ARRAY['empty', '(,2025-10-26 02:30:00+00)', '[2025-10-26 00:30:00+00,)',
                               '[-infinity,2025-10-26 02:30:00+00)', '[2025-10-26 00:30:00+00,infinity)',
                               '(2025-10-26 00:30:00+00,2025-10-26 01:30:00+00]']::tstzrange[]
    LOOP
        BEGIN
            INSERT INTO pg_temp.migo_time_ranges
            SELECT 'invalid_range', tenant_id, venue_id, resource_id, bad
            FROM pg_temp.migo_time_ranges WHERE label = 'a1';
            RAISE EXCEPTION 'Неограниченный, пустой или несовместимый диапазон неожиданно принят.';
        EXCEPTION WHEN check_violation THEN
            GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
            IF rejected_constraint IS DISTINCT FROM 'migo_time_half_open' THEN
                RAISE;
            END IF;
        END;
    END LOOP;
END;
$proof$;

SELECT json_build_object(
    'survivors', ARRAY(SELECT label FROM pg_temp.migo_time_ranges ORDER BY label),
    'a1_adjacency', (SELECT NOT (p.during && n.during) AND upper(p.during) = lower(n.during)
                     FROM pg_temp.migo_time_ranges p, pg_temp.migo_time_ranges n
                     WHERE p.label = 'a1_before' AND n.label = 'a1'),
    'shared_trainer_adjacency', (SELECT NOT (p.during && n.during) AND upper(p.during) = lower(n.during)
                             AND p.tenant_id = n.tenant_id AND p.resource_id = n.resource_id
                             AND p.venue_id <> n.venue_id
                     FROM pg_temp.migo_time_ranges p, pg_temp.migo_time_ranges n
                     WHERE p.label = 'a1' AND n.label = 'a2')
);
ROLLBACK;
SELECT to_regclass('pg_temp.migo_time_ranges') IS NULL
    AND NOT EXISTS (SELECT 1 FROM pg_extension WHERE extname='btree_gist');
