-- Только одноразовая репетиция 105-05A, не миграция и не production bootstrap.
BEGIN;
CREATE ROLE migo_probe_route_owner NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE migo_probe_resolver NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;

CREATE SCHEMA migo_resolver_private AUTHORIZATION migo_probe_route_owner;
CREATE SCHEMA migo_resolver_gate AUTHORIZATION migo_probe_route_owner;
CREATE SCHEMA migo_resolver_club_probe AUTHORIZATION migo_owner;
REVOKE ALL ON SCHEMA migo_resolver_private, migo_resolver_gate, migo_resolver_club_probe FROM PUBLIC;

SET LOCAL ROLE migo_owner;
-- Закрытая таблица имитирует клубные данные только для доказательства ACL: реальный каталог не меняется.
CREATE TABLE migo_resolver_club_probe.marker(tenant_id uuid PRIMARY KEY);
INSERT INTO migo_resolver_club_probe.marker VALUES
    ('10000000-0000-0000-0000-000000000001'), ('10000000-0000-0000-0000-000000000002');
RESET ROLE;

SET LOCAL ROLE migo_probe_route_owner;
-- Это настройка создателя во всей одноразовой БД: отзыв только в одной схеме не отменяет глобальный default.
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;
ALTER DEFAULT PRIVILEGES REVOKE USAGE ON TYPES FROM PUBLIC;
CREATE TYPE migo_resolver_private.route_kind AS ENUM ('public_id', 'channel_installation', 'merchant');
REVOKE ALL ON TYPE migo_resolver_private.route_kind FROM PUBLIC;
CREATE TABLE migo_resolver_private.route_key (
    route_kind migo_resolver_private.route_kind NOT NULL,
    provider text COLLATE "C" NOT NULL,
    environment text COLLATE "C" NOT NULL,
    exact_key text COLLATE "C" NOT NULL CHECK (char_length(exact_key) BETWEEN 1 AND 80),
    tenant_id uuid NOT NULL,
    active boolean NOT NULL,
    PRIMARY KEY (route_kind, provider, environment, exact_key, tenant_id),
    CHECK ((route_kind = 'public_id' AND provider = '' AND environment = '')
        OR (route_kind = 'channel_installation' AND provider IN ('telegram','max') AND environment = '')
        OR (route_kind = 'merchant' AND provider IN ('fixture-psp-a','fixture-psp-b')
            AND environment IN ('fixture-env-a','fixture-env-b')))
);

-- Повторённый active ключ у разных tenant моделирует ошибку источника, а не разрешённую конфигурацию.
INSERT INTO migo_resolver_private.route_key VALUES
    ('public_id','','','fixture-a','10000000-0000-0000-0000-000000000001',true),
    ('public_id','','','fixture-b','10000000-0000-0000-0000-000000000002',true),
    ('public_id','','','fixture-disabled','10000000-0000-0000-0000-000000000001',false),
    ('public_id','','','fixture-conflict','10000000-0000-0000-0000-000000000001',true),
    ('public_id','','','fixture-conflict','10000000-0000-0000-0000-000000000002',true),
    ('public_id','','','fixture-rotation','10000000-0000-0000-0000-000000000001',false),
    ('public_id','','','fixture-rotation','10000000-0000-0000-0000-000000000002',true),
    ('channel_installation','telegram','','fixture-installation','10000000-0000-0000-0000-000000000001',true),
    ('channel_installation','max','','fixture-installation','10000000-0000-0000-0000-000000000002',true),
    ('merchant','fixture-psp-a','fixture-env-a','fixture-account','10000000-0000-0000-0000-000000000001',true),
    ('merchant','fixture-psp-a','fixture-env-b','fixture-account','10000000-0000-0000-0000-000000000002',true),
    ('merchant','fixture-psp-b','fixture-env-a','fixture-account','10000000-0000-0000-0000-000000000002',true);

CREATE FUNCTION migo_resolver_gate.resolve_tenant(
    route_kind text, provider text, environment text, exact_key text
) RETURNS uuid
LANGUAGE sql STABLE STRICT SECURITY DEFINER
SET search_path = pg_catalog, migo_resolver_private, pg_temp
AS $$
    SELECT CASE WHEN count(*) = 1 THEN (array_agg(candidate.tenant_id))[1] END
    FROM (
        SELECT entry.tenant_id
        FROM migo_resolver_private.route_key AS entry
        WHERE entry.route_kind = CASE $1
                WHEN 'public_id' THEN 'public_id'::migo_resolver_private.route_kind
                WHEN 'channel_installation' THEN 'channel_installation'::migo_resolver_private.route_kind
                WHEN 'merchant' THEN 'merchant'::migo_resolver_private.route_kind
            END
          AND entry.provider = $2 AND entry.environment = $3 AND entry.exact_key = $4 AND entry.active
        LIMIT 2
    ) AS candidate;
$$;
REVOKE ALL ON FUNCTION migo_resolver_gate.resolve_tenant(text,text,text,text) FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_resolver_gate TO migo_probe_resolver;
GRANT EXECUTE ON FUNCTION migo_resolver_gate.resolve_tenant(text,text,text,text) TO migo_probe_resolver;

-- В доступной входной схеме новые объекты не наследуют EXECUTE/USAGE или чтение.
CREATE FUNCTION migo_resolver_gate.default_function_probe() RETURNS integer LANGUAGE sql AS 'SELECT 1';
CREATE TYPE migo_resolver_gate.default_type_probe AS ENUM ('fixture');
CREATE TABLE migo_resolver_gate.default_table_probe(id integer);
RESET ROLE;
COMMIT;
