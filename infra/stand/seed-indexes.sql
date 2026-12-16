UPDATE pg_temp.migo_seed_fact
SET during = tstzrange(TIMESTAMPTZ '2030-01-01 00:00:00+00' + starts * interval '1 minute',
                       TIMESTAMPTZ '2030-01-01 00:00:00+00' + ends * interval '1 minute', '[)');
-- Только кандидаты для этой временной проекции; не решения для продуктовой БД.
CREATE INDEX ON pg_temp.migo_seed_fact USING gist(during) WHERE active=1;
CREATE INDEX ON pg_temp.migo_seed_fact (org, site, starts, id);
CREATE INDEX ON pg_temp.migo_seed_fact (org, person, happened DESC, id DESC);
CREATE INDEX ON pg_temp.migo_seed_fact (org, due, id) WHERE queued=1;
CREATE INDEX ON pg_temp.migo_seed_fact (org, provider, site, reference);
ANALYZE pg_temp.migo_seed_fact;
