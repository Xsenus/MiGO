-- D5: явно опубликованные effective windows/горизонт; это не новый ledger ремонтов и занятости.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_meta."__ConfirmLedgerMigrationsHistory"') IS NULL THEN
        RAISE check_violation USING MESSAGE='D5 requires the versioned D4 confirm schema';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__ConfirmLedgerMigrationsHistory"
                   WHERE "MigrationId"='20261217000200_ConfirmLedgerBaseline') THEN
        RAISE check_violation USING MESSAGE='D5 D4 prerequisite does not match';
    END IF;
END;
$$;
CREATE SCHEMA migo_d5_availability;
REVOKE ALL ON SCHEMA migo_d5_availability FROM PUBLIC;

CREATE TABLE migo_d5_availability.edition (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    revision bigint NOT NULL CHECK (revision>0),
    zone_name text NOT NULL,
    horizon tstzrange NOT NULL,
    valid_from timestamptz NOT NULL CHECK (isfinite(valid_from)),
    valid_until timestamptz NOT NULL CHECK (isfinite(valid_until) AND valid_from<valid_until),
    PRIMARY KEY (tenant_id,venue_id,revision),
    FOREIGN KEY (tenant_id,venue_id) REFERENCES migo_catalog.venue(tenant_id,id) ON DELETE RESTRICT,
    CHECK (NOT isempty(horizon) AND NOT lower_inf(horizon) AND NOT upper_inf(horizon)
       AND isfinite(lower(horizon)) AND isfinite(upper(horizon)) AND lower_inc(horizon) AND NOT upper_inc(horizon)
       AND lower(horizon)>=TIMESTAMPTZ '0001-01-01 00:00:00+00'
       AND upper(horizon)<=TIMESTAMPTZ '9999-12-31 23:59:59.999999+00')
);

CREATE TABLE migo_d5_availability.resource_scope (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    revision bigint NOT NULL,
    resource_id uuid NOT NULL,
    open_count integer NOT NULL CHECK (open_count BETWEEN 0 AND 256),
    break_count integer NOT NULL CHECK (break_count BETWEEN 0 AND 256),
    closed_count integer NOT NULL CHECK (closed_count BETWEEN 0 AND 256),
    PRIMARY KEY (tenant_id,venue_id,revision,resource_id),
    FOREIGN KEY (tenant_id,venue_id,revision) REFERENCES migo_d5_availability.edition(tenant_id,venue_id,revision) ON DELETE RESTRICT,
    FOREIGN KEY (tenant_id,venue_id,resource_id) REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id) ON DELETE RESTRICT,
    CHECK (open_count+break_count+closed_count <= 256)
);

CREATE TABLE migo_d5_availability.effective_window (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    revision bigint NOT NULL,
    resource_id uuid NOT NULL,
    kind smallint NOT NULL CHECK (kind IN (1,2,3)), -- обычные часы, перерыв, закрывающее исключение
    ordinal smallint NOT NULL CHECK (ordinal BETWEEN 1 AND 256),
    span tstzrange NOT NULL,
    PRIMARY KEY (tenant_id,venue_id,revision,resource_id,kind,ordinal),
    FOREIGN KEY (tenant_id,venue_id,revision,resource_id)
        REFERENCES migo_d5_availability.resource_scope(tenant_id,venue_id,revision,resource_id) ON DELETE RESTRICT,
    CHECK (NOT isempty(span) AND NOT lower_inf(span) AND NOT upper_inf(span)
       AND isfinite(lower(span)) AND isfinite(upper(span)) AND lower_inc(span) AND NOT upper_inc(span)
       AND lower(span)>=TIMESTAMPTZ '0001-01-01 00:00:00+00'
       AND upper(span)<=TIMESTAMPTZ '9999-12-31 23:59:59.999999+00')
);

CREATE TABLE migo_d5_availability.publication (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    revision bigint NOT NULL,
    PRIMARY KEY (tenant_id,venue_id,revision),
    FOREIGN KEY (tenant_id,venue_id,revision)
        REFERENCES migo_d5_availability.edition(tenant_id,venue_id,revision) ON DELETE RESTRICT
);

-- Версии/состав append-only; после публикации нельзя дополнить даже ошибочную версию. Нужна новая.
-- Надёжный порядок при конкуренции с D4 задаёт общий tenant gate у fixture-издателя, не пользовательский SQL.
CREATE FUNCTION migo_d5_availability.protect_published() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    IF TG_OP <> 'INSERT' THEN
        RAISE check_violation USING MESSAGE='D5 effective publications are immutable', CONSTRAINT='d5_immutable_policy';
    END IF;
    IF EXISTS (SELECT FROM migo_d5_availability.publication p
               WHERE (p.tenant_id,p.venue_id,p.revision)=(NEW.tenant_id,NEW.venue_id,NEW.revision)) THEN
        RAISE check_violation USING MESSAGE='D5 publication cannot be amended', CONSTRAINT='d5_immutable_policy';
    END IF;
    RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION migo_d5_availability.protect_published() FROM PUBLIC;
CREATE TRIGGER d5_immutable BEFORE UPDATE OR DELETE ON migo_d5_availability.edition
    FOR EACH ROW EXECUTE FUNCTION migo_d5_availability.protect_published();
CREATE TRIGGER d5_immutable BEFORE UPDATE OR DELETE ON migo_d5_availability.publication
    FOR EACH ROW EXECUTE FUNCTION migo_d5_availability.protect_published();
CREATE TRIGGER d5_immutable BEFORE INSERT OR UPDATE OR DELETE ON migo_d5_availability.resource_scope
    FOR EACH ROW EXECUTE FUNCTION migo_d5_availability.protect_published();
CREATE TRIGGER d5_immutable BEFORE INSERT OR UPDATE OR DELETE ON migo_d5_availability.effective_window
    FOR EACH ROW EXECUTE FUNCTION migo_d5_availability.protect_published();

ALTER TABLE migo_d5_availability.edition ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.edition FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.publication ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.publication FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.resource_scope ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.resource_scope FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.effective_window ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.effective_window FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_scope ON migo_d5_availability.edition TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_scope ON migo_d5_availability.publication TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_scope ON migo_d5_availability.resource_scope TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_scope ON migo_d5_availability.effective_window TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
REVOKE ALL ON ALL TABLES IN SCHEMA migo_d5_availability FROM PUBLIC;
