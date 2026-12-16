-- MIGO-102-01: каталог, без книги занятости. Исполняется EF под NOLOGIN owner.
CREATE SCHEMA migo_catalog;
REVOKE ALL ON SCHEMA migo_catalog FROM PUBLIC;

-- Значение приходит только из серверной транзакции. Пустое и неверное значение не дают строк.
CREATE FUNCTION migo_catalog.tenant_scope() RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE
        WHEN pg_input_is_valid(value, 'uuid') THEN value::uuid
        ELSE NULL
    END
    FROM (SELECT NULLIF(current_setting('migo.tenant_id', true), '') AS value) scope
$$;

-- Только имена зон из tzdata сервера, без сокращений и нештатных посиксовских смещений.
CREATE FUNCTION migo_catalog.valid_iana_zone(zone_name text) RETURNS boolean
LANGUAGE sql STABLE STRICT SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
    SELECT (zone_name = 'UTC' OR (
            zone_name ~ '^[A-Za-z][A-Za-z0-9_+-]*(/[A-Za-z0-9_+-]+)+$'
            AND zone_name NOT LIKE 'posix/%' AND zone_name NOT LIKE 'right/%'
        ))
        AND EXISTS (SELECT 1 FROM pg_catalog.pg_timezone_names AS t WHERE t.name = zone_name)
$$;
REVOKE ALL ON FUNCTION migo_catalog.tenant_scope(), migo_catalog.valid_iana_zone(text) FROM PUBLIC;

CREATE TABLE migo_catalog.tenant (
    id uuid PRIMARY KEY,
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0)
);

CREATE TABLE migo_catalog.venue (
    tenant_id uuid NOT NULL REFERENCES migo_catalog.tenant(id) ON DELETE RESTRICT,
    id uuid NOT NULL,
    timezone_name text NOT NULL CHECK (migo_catalog.valid_iana_zone(timezone_name)),
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    PRIMARY KEY (tenant_id, id)
);

CREATE TABLE migo_catalog.resource (
    tenant_id uuid NOT NULL REFERENCES migo_catalog.tenant(id) ON DELETE RESTRICT,
    id uuid NOT NULL,
    kind text NOT NULL CHECK (kind IN ('court', 'coach')),
    court_venue_id uuid,
    created_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (tenant_id, id, kind),
    UNIQUE (tenant_id, id, court_venue_id),
    CHECK ((kind = 'court') = (court_venue_id IS NOT NULL)),
    FOREIGN KEY (tenant_id, court_venue_id) REFERENCES migo_catalog.venue(tenant_id, id) ON DELETE RESTRICT
);

CREATE TABLE migo_catalog.resource_venue (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    resource_id uuid NOT NULL,
    kind text NOT NULL,
    -- Для корта дополнительная ссылка делает возможной только его домашнюю площадку.
    -- Для тренера NULL отключает только этот FK; вид/клуб всё равно проверяют другие составные ссылки.
    court_venue_id uuid GENERATED ALWAYS AS (CASE WHEN kind = 'court' THEN venue_id END) STORED,
    PRIMARY KEY (tenant_id, venue_id, resource_id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_catalog.venue(tenant_id, id) ON DELETE RESTRICT,
    FOREIGN KEY (tenant_id, resource_id, kind) REFERENCES migo_catalog.resource(tenant_id, id, kind) ON DELETE RESTRICT,
    FOREIGN KEY (tenant_id, resource_id, court_venue_id) REFERENCES migo_catalog.resource(tenant_id, id, court_venue_id)
        ON DELETE RESTRICT
);

ALTER TABLE migo_catalog.tenant ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_catalog.tenant FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON migo_catalog.tenant TO migo_owner, migo_api
    USING (id = migo_catalog.tenant_scope()) WITH CHECK (id = migo_catalog.tenant_scope());

ALTER TABLE migo_catalog.venue ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_catalog.venue FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON migo_catalog.venue TO migo_owner, migo_api
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

ALTER TABLE migo_catalog.resource ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_catalog.resource FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON migo_catalog.resource TO migo_owner, migo_api
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

ALTER TABLE migo_catalog.resource_venue ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_catalog.resource_venue FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON migo_catalog.resource_venue TO migo_owner, migo_api
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

REVOKE ALL ON ALL TABLES IN SCHEMA migo_catalog FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_catalog TO migo_api;
GRANT SELECT ON migo_catalog.tenant, migo_catalog.venue, migo_catalog.resource, migo_catalog.resource_venue TO migo_api;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope() TO migo_api;
