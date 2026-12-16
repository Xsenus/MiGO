-- Кандидат внутреннего read-only контракта. Выполняется только в одноразовом Stand, не EF-миграция.
CREATE SCHEMA migo_c1_read;
REVOKE ALL ON SCHEMA migo_c1_read FROM PUBLIC;

CREATE TABLE migo_c1_read.tenant_state (
    tenant_id uuid PRIMARY KEY REFERENCES migo_catalog.tenant(id),
    enabled boolean NOT NULL,
    revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0)
);
CREATE TABLE migo_c1_read.membership (
    tenant_id uuid NOT NULL REFERENCES migo_c1_read.tenant_state(tenant_id),
    account_id uuid NOT NULL,
    active boolean NOT NULL,
    revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
    PRIMARY KEY (tenant_id, account_id)
);
CREATE TABLE migo_c1_read.session (
    tenant_id uuid NOT NULL,
    account_id uuid NOT NULL,
    session_id uuid NOT NULL,
    starts_at timestamptz NOT NULL CHECK (isfinite(starts_at)),
    expires_at timestamptz NOT NULL CHECK (isfinite(expires_at) AND starts_at < expires_at),
    revoked_at timestamptz CHECK (isfinite(revoked_at)),
    revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
    PRIMARY KEY (tenant_id, session_id),
    FOREIGN KEY (tenant_id, account_id) REFERENCES migo_c1_read.membership(tenant_id, account_id)
);
CREATE TABLE migo_c1_read.venue_calendar_projection (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    data_revision bigint NOT NULL DEFAULT 1 CHECK (data_revision > 0),
    PRIMARY KEY (tenant_id, venue_id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_catalog.venue(tenant_id, id)
);
CREATE TABLE migo_c1_read.venue_grant (
    tenant_id uuid NOT NULL,
    account_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    active boolean NOT NULL,
    move_allowed boolean NOT NULL DEFAULT false,
    revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
    PRIMARY KEY (tenant_id, account_id, venue_id),
    FOREIGN KEY (tenant_id, account_id) REFERENCES migo_c1_read.membership(tenant_id, account_id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_c1_read.venue_calendar_projection(tenant_id, venue_id)
);
CREATE TABLE migo_c1_read.booking (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    id uuid NOT NULL,
    client_id uuid NOT NULL,
    starts_at timestamptz NOT NULL CHECK (isfinite(starts_at)),
    ends_at timestamptz NOT NULL CHECK (isfinite(ends_at) AND starts_at < ends_at),
    state smallint NOT NULL CHECK (state BETWEEN 1 AND 3),
    PRIMARY KEY (tenant_id, venue_id, id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_c1_read.venue_calendar_projection(tenant_id, venue_id)
);

-- Любое изменение существующего auth-факта меняет ревизию. Ключи живого контура
-- не переиспользуются: отзыв флагом/датой, живые строки не меняют владельца/ключ.
CREATE FUNCTION migo_c1_read.advance_authority_revision() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF (to_jsonb(NEW) - TG_ARGV - 'revision') IS DISTINCT FROM
       (to_jsonb(OLD) - TG_ARGV - 'revision') THEN
        RAISE check_violation USING MESSAGE = 'immutable authority identity';
    END IF;
    NEW.revision := OLD.revision + 1;
    RETURN NEW;
END;
$$;
CREATE TRIGGER tenant_revision BEFORE UPDATE ON migo_c1_read.tenant_state
    FOR EACH ROW EXECUTE FUNCTION migo_c1_read.advance_authority_revision('enabled');
CREATE TRIGGER member_revision BEFORE UPDATE ON migo_c1_read.membership
    FOR EACH ROW EXECUTE FUNCTION migo_c1_read.advance_authority_revision('active');
CREATE TRIGGER session_revision BEFORE UPDATE ON migo_c1_read.session
    FOR EACH ROW EXECUTE FUNCTION migo_c1_read.advance_authority_revision('revoked_at', 'starts_at', 'expires_at');
CREATE TRIGGER grant_revision BEFORE UPDATE ON migo_c1_read.venue_grant
    FOR EACH ROW EXECUTE FUNCTION migo_c1_read.advance_authority_revision('active', 'move_allowed');

-- Ведём ревизию представления в той же транзакции, что и изменение строки.
CREATE FUNCTION migo_c1_read.advance_data_revision() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    t uuid;
    v uuid;
BEGIN
    IF TG_OP = 'UPDATE' AND (OLD.tenant_id, OLD.venue_id, OLD.id) IS DISTINCT FROM
                           (NEW.tenant_id, NEW.venue_id, NEW.id) THEN
        RAISE check_violation USING MESSAGE = 'immutable booking projection identity';
    END IF;
    IF TG_OP = 'DELETE' THEN
        t := OLD.tenant_id; v := OLD.venue_id;
    ELSE
        t := NEW.tenant_id; v := NEW.venue_id;
    END IF;
    UPDATE migo_c1_read.venue_calendar_projection SET data_revision = data_revision + 1
        WHERE tenant_id=t AND venue_id=v;
    IF NOT FOUND THEN
        RAISE check_violation USING MESSAGE = 'venue projection revision not updated';
    END IF;
    RETURN NULL;
END;
$$;
CREATE TRIGGER booking_revision AFTER INSERT OR UPDATE OR DELETE ON migo_c1_read.booking
    FOR EACH ROW EXECUTE FUNCTION migo_c1_read.advance_data_revision();

-- Закрытая статическая группа таблиц. Только tenant scope; venue авторизуется в приложении.
ALTER TABLE migo_c1_read.tenant_state ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.tenant_state FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON migo_c1_read.tenant_state TO migo_owner, migo_c1_reader
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

ALTER TABLE migo_c1_read.membership ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.membership FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON migo_c1_read.membership TO migo_owner, migo_c1_reader
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

ALTER TABLE migo_c1_read.session ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.session FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON migo_c1_read.session TO migo_owner, migo_c1_reader
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

ALTER TABLE migo_c1_read.venue_grant ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.venue_grant FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON migo_c1_read.venue_grant TO migo_owner, migo_c1_reader
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

ALTER TABLE migo_c1_read.venue_calendar_projection ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.venue_calendar_projection FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON migo_c1_read.venue_calendar_projection TO migo_owner, migo_c1_reader
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());

ALTER TABLE migo_c1_read.booking ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.booking FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON migo_c1_read.booking TO migo_owner, migo_c1_reader
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());
REVOKE ALL ON ALL TABLES IN SCHEMA migo_c1_read FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA migo_c1_read FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_c1_read, migo_catalog TO migo_c1_reader;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope() TO migo_c1_reader;
GRANT SELECT ON migo_c1_read.tenant_state, migo_c1_read.membership, migo_c1_read.session,
    migo_c1_read.venue_grant, migo_c1_read.venue_calendar_projection, migo_c1_read.booking TO migo_c1_reader;
