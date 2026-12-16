-- MIGO-101-05: измерительная проекция, не продуктовая схема и не миграция.
CREATE TEMP TABLE pg_temp.migo_seed_fact (
    id integer, org integer, site integer, resource integer, person integer,
    starts integer, ends integer, happened integer, due integer,
    active integer, queued integer, provider integer, reference integer,
    during tstzrange
) ON COMMIT DROP;
