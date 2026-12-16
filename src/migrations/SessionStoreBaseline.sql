-- Внутренняя Stand миграция: без SDK, bearer, контактов, provider ID, роли площадки или продуктивных grants.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_meta."__CatalogMigrationsHistory"') IS NULL THEN
        RAISE check_violation USING MESSAGE='catalog prerequisite is missing';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__CatalogMigrationsHistory" WHERE "MigrationId"='20261216000200_CatalogBaseline')
       OR NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname='migo_session_probe_reader'
                      AND NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
                      AND NOT rolinherit AND NOT rolcanlogin)
       OR EXISTS (SELECT FROM pg_catalog.pg_auth_members WHERE member=pg_catalog.to_regrole('migo_session_probe_reader')
                       OR roleid=pg_catalog.to_regrole('migo_session_probe_reader')) THEN
        RAISE check_violation USING MESSAGE='session stand prerequisites are missing';
    END IF;
END;
$$;

CREATE SCHEMA migo_session_store;
REVOKE ALL ON SCHEMA migo_session_store FROM PUBLIC;

CREATE FUNCTION migo_session_store.scope_uuid(setting_name text) RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE WHEN pg_catalog.pg_input_is_valid(value, 'uuid') THEN value::uuid END
    FROM (SELECT NULLIF(pg_catalog.current_setting(setting_name, true), '')) AS scope(value)
$$;
REVOKE ALL ON FUNCTION migo_session_store.scope_uuid(text) FROM PUBLIC;

-- Общая identity authority не утверждена: account_id — opaque ссылка доверенного входа, не реестр людей.
-- Повторное членство создаёт новую инкарнацию; отозванная не может снова авторизовать старую сессию.
CREATE TABLE migo_session_store.membership_admission (
    tenant_id uuid NOT NULL REFERENCES migo_catalog.tenant(id) ON DELETE RESTRICT,
    account_id uuid NOT NULL CHECK (account_id <> '00000000-0000-0000-0000-000000000000'),
    admission_id uuid NOT NULL CHECK (admission_id <> '00000000-0000-0000-0000-000000000000'),
    admitted_at timestamptz NOT NULL DEFAULT clock_timestamp() CHECK (isfinite(admitted_at)),
    revoked_at timestamptz CHECK (isfinite(revoked_at)),
    PRIMARY KEY (tenant_id, account_id, admission_id)
);
CREATE UNIQUE INDEX one_open_admission ON migo_session_store.membership_admission(tenant_id, account_id)
    WHERE revoked_at IS NULL;

CREATE TABLE migo_session_store.verified_session (
    tenant_id uuid NOT NULL,
    session_id uuid NOT NULL CHECK (session_id <> '00000000-0000-0000-0000-000000000000'),
    account_id uuid NOT NULL,
    admission_id uuid NOT NULL,
    starts_at timestamptz NOT NULL CHECK (isfinite(starts_at)),
    expires_at timestamptz NOT NULL CHECK (isfinite(expires_at) AND starts_at < expires_at),
    revoked_at timestamptz CHECK (isfinite(revoked_at)),
    PRIMARY KEY (tenant_id, session_id),
    CONSTRAINT session_id_installation_unique UNIQUE (session_id),
    FOREIGN KEY (tenant_id, account_id, admission_id)
        REFERENCES migo_session_store.membership_admission(tenant_id, account_id, admission_id) ON DELETE RESTRICT
);
CREATE INDEX sessions_by_admission ON migo_session_store.verified_session(tenant_id, account_id, admission_id);

-- Единственный UPDATE записи — переход к revoked; момент выставляет сама БД, остальная строка неизменна.
CREATE FUNCTION migo_session_store.one_way_revocation() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF OLD.revoked_at IS NOT NULL OR NEW.revoked_at IS NULL THEN
        RAISE check_violation USING MESSAGE='session store facts only allow a one-way revocation';
    END IF;
    NEW.revoked_at := OLD.revoked_at;
    IF NEW IS DISTINCT FROM OLD THEN
        RAISE check_violation USING MESSAGE='session store scope and lifespan are immutable';
    END IF;
    NEW.revoked_at := pg_catalog.clock_timestamp();
    RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION migo_session_store.one_way_revocation() FROM PUBLIC;
CREATE TRIGGER revoke_admission BEFORE UPDATE ON migo_session_store.membership_admission
    FOR EACH ROW EXECUTE FUNCTION migo_session_store.one_way_revocation();
CREATE TRIGGER revoke_session BEFORE UPDATE ON migo_session_store.verified_session
    FOR EACH ROW EXECUTE FUNCTION migo_session_store.one_way_revocation();

ALTER TABLE migo_session_store.membership_admission ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_session_store.membership_admission FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_session_store.verified_session ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_session_store.verified_session FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_tenant ON migo_session_store.membership_admission TO migo_owner
    USING (tenant_id=migo_session_store.scope_uuid('migo.tenant_id')) WITH CHECK (tenant_id=migo_session_store.scope_uuid('migo.tenant_id'));
CREATE POLICY owner_tenant ON migo_session_store.verified_session TO migo_owner
    USING (tenant_id=migo_session_store.scope_uuid('migo.tenant_id')) WITH CHECK (tenant_id=migo_session_store.scope_uuid('migo.tenant_id'));
CREATE POLICY reader_scope ON migo_session_store.membership_admission FOR SELECT TO migo_session_probe_reader
    USING (tenant_id=migo_session_store.scope_uuid('migo.tenant_id') AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY reader_scope ON migo_session_store.verified_session FOR SELECT TO migo_session_probe_reader
    USING (tenant_id=migo_session_store.scope_uuid('migo.tenant_id') AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));

REVOKE ALL ON ALL TABLES IN SCHEMA migo_session_store FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_session_store TO migo_session_probe_reader;
GRANT EXECUTE ON FUNCTION migo_session_store.scope_uuid(text) TO migo_session_probe_reader;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_session_probe_reader;
GRANT SELECT (tenant_id,session_id,account_id,admission_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_session_probe_reader;
