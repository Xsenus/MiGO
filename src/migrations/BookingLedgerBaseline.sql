-- D3: opt-in подтверждённая книга, отдельно от proof-таблиц и иных миграций.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_meta."__CatalogMigrationsHistory"') IS NULL THEN
        RAISE check_violation USING MESSAGE='booking catalog prerequisite is missing';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__CatalogMigrationsHistory" WHERE "MigrationId"='20261216000200_CatalogBaseline')
       OR NOT EXISTS (
           SELECT FROM pg_catalog.pg_extension e JOIN pg_catalog.pg_namespace n ON n.oid=e.extnamespace
           WHERE e.extname='btree_gist' AND e.extversion='1.8' AND n.nspname='migo_extensions'
             AND pg_catalog.pg_get_userbyid(e.extowner)='migo_bootstrap' AND n.nspowner=e.extowner
       ) THEN
        RAISE check_violation USING MESSAGE='booking extension/catalog bootstrap does not match D3';
    END IF;
    -- Точные прямые ACL до первого DDL книги, а не вывод из одного has_schema_privilege(owner).
    IF NOT (SELECT count(*)=3 AND COALESCE(bool_and(NOT a.is_grantable AND a.grantor=n.nspowner AND (
                    (a.grantee=n.nspowner AND a.privilege_type IN ('USAGE','CREATE'))
                    OR (a.grantee='migo_owner'::regrole AND a.privilege_type='USAGE'))), false)
            FROM pg_catalog.pg_namespace n
            CROSS JOIN LATERAL pg_catalog.aclexplode(COALESCE(n.nspacl,pg_catalog.acldefault('n',n.nspowner))) a
            WHERE n.nspname='migo_extensions')
       OR pg_catalog.has_schema_privilege('migo_owner','migo_extensions','CREATE')
       OR EXISTS (
           SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
           CROSS JOIN LATERAL pg_catalog.aclexplode(COALESCE(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
           WHERE n.nspname='migo_extensions' AND a.grantee=0 AND a.privilege_type='EXECUTE'
       ) THEN
        RAISE check_violation USING MESSAGE='booking extension schema/routine ACL is not closed';
    END IF;
END;
$$;

CREATE SCHEMA migo_booking;
REVOKE ALL ON SCHEMA migo_booking FROM PUBLIC;

CREATE TABLE migo_booking.booking (
    tenant_id uuid NOT NULL REFERENCES migo_catalog.tenant(id) ON DELETE RESTRICT,
    id uuid NOT NULL,
    current_snapshot_id uuid NOT NULL,
    state text NOT NULL CHECK (state='confirmed'),
    PRIMARY KEY (tenant_id,id),
    UNIQUE (tenant_id,id,current_snapshot_id)
);

CREATE TABLE migo_booking.booking_snapshot (
    tenant_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    id uuid NOT NULL,
    version bigint NOT NULL CHECK (version>0),
    venue_id uuid NOT NULL,
    game tstzrange NOT NULL,
    coach_required boolean NOT NULL,
    required_court text GENERATED ALWAYS AS ('court'::text) STORED,
    required_coach text GENERATED ALWAYS AS (CASE WHEN coach_required THEN 'coach'::text END) STORED,
    PRIMARY KEY (tenant_id,booking_id,id),
    UNIQUE (tenant_id,booking_id,version),
    UNIQUE (tenant_id,booking_id,id,venue_id),
    UNIQUE (tenant_id,booking_id,id,venue_id,game),
    UNIQUE (tenant_id,booking_id,id,coach_required),
    FOREIGN KEY (tenant_id,booking_id) REFERENCES migo_booking.booking(tenant_id,id) ON DELETE RESTRICT,
    CONSTRAINT d3_snapshot_venue FOREIGN KEY (tenant_id,venue_id)
        REFERENCES migo_catalog.venue(tenant_id,id) ON DELETE RESTRICT,
    CONSTRAINT d3_game_window CHECK (NOT isempty(game) AND NOT lower_inf(game) AND NOT upper_inf(game)
        AND isfinite(lower(game)) AND isfinite(upper(game)) AND lower_inc(game) AND NOT upper_inc(game))
);

CREATE TABLE migo_booking.snapshot_requirement (
    tenant_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    id uuid NOT NULL,
    venue_id uuid NOT NULL,
    kind text NOT NULL CHECK (kind IN ('court','coach')),
    game tstzrange NOT NULL,
    buffer_before_seconds integer NOT NULL CHECK (buffer_before_seconds BETWEEN 0 AND 86400),
    buffer_after_seconds integer NOT NULL CHECK (buffer_after_seconds BETWEEN 0 AND 86400),
    -- Рабочее время уже переводится в UTC. Буферы — фиксированные секунды, не wall clock и не дни DST.
    during tstzrange GENERATED ALWAYS AS (
        tstzrange(
          ((lower(game) AT TIME ZONE 'UTC') - make_interval(secs=>buffer_before_seconds)) AT TIME ZONE 'UTC',
          ((upper(game) AT TIME ZONE 'UTC') + make_interval(secs=>buffer_after_seconds)) AT TIME ZONE 'UTC',
          '[)')
    ) STORED NOT NULL,
    only_when_coach_required boolean GENERATED ALWAYS AS (CASE WHEN kind='coach' THEN true END) STORED,
    PRIMARY KEY (tenant_id,booking_id,snapshot_id,id),
    UNIQUE (tenant_id,booking_id,snapshot_id,kind),
    UNIQUE (tenant_id,booking_id,snapshot_id,id,venue_id,kind,during),
    CONSTRAINT d3_requirement_snapshot_window FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id,game)
       REFERENCES migo_booking.booking_snapshot(tenant_id,booking_id,id,venue_id,game) ON DELETE RESTRICT,
    CONSTRAINT d3_coach_only_if_required FOREIGN KEY (tenant_id,booking_id,snapshot_id,only_when_coach_required)
       REFERENCES migo_booking.booking_snapshot(tenant_id,booking_id,id,coach_required) ON DELETE RESTRICT
);

CREATE TABLE migo_booking.allocation (
    tenant_id uuid NOT NULL,
    id uuid NOT NULL,
    venue_id uuid NOT NULL,
    resource_id uuid NOT NULL,
    kind text NOT NULL CHECK (kind IN ('court','coach')),
    during tstzrange NOT NULL,
    state text NOT NULL CHECK (state='confirmed'),
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    requirement_id uuid NOT NULL,
    PRIMARY KEY (tenant_id,id),
    UNIQUE (tenant_id,booking_id,snapshot_id,requirement_id),
    CONSTRAINT d3_allocation_window CHECK (NOT isempty(during) AND NOT lower_inf(during) AND NOT upper_inf(during)
        AND isfinite(lower(during)) AND isfinite(upper(during)) AND lower_inc(during) AND NOT upper_inc(during)),
    CONSTRAINT d3_typed_resource FOREIGN KEY (tenant_id,resource_id,kind)
        REFERENCES migo_catalog.resource(tenant_id,id,kind) ON DELETE RESTRICT,
    CONSTRAINT d3_resource_placement FOREIGN KEY (tenant_id,venue_id,resource_id)
        REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id) ON DELETE RESTRICT,
    CONSTRAINT d3_allocation_snapshot_scope FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id)
        REFERENCES migo_booking.booking_snapshot(tenant_id,booking_id,id,venue_id) ON DELETE RESTRICT,
    CONSTRAINT d3_exact_requirement FOREIGN KEY (tenant_id,booking_id,snapshot_id,requirement_id,venue_id,kind,during)
        REFERENCES migo_booking.snapshot_requirement(tenant_id,booking_id,snapshot_id,id,venue_id,kind,during) ON DELETE RESTRICT,
    CONSTRAINT d3_active_is_current FOREIGN KEY (tenant_id,booking_id,snapshot_id)
        REFERENCES migo_booking.booking(tenant_id,id,current_snapshot_id) DEFERRABLE INITIALLY DEFERRED,
    -- Общий тренер занят для всего tenant; venue отсутствует в GiST.
    CONSTRAINT d3_no_overlap EXCLUDE USING gist (
        tenant_id migo_extensions.gist_uuid_ops WITH =,
        resource_id migo_extensions.gist_uuid_ops WITH =,
        during WITH &&
    ) WHERE (state IN ('held','confirmed','blocked'))
);

-- Отложенный замкнутый комплект: не достаточно просто не пересечься.
ALTER TABLE migo_booking.booking ADD CONSTRAINT d3_current_snapshot FOREIGN KEY (tenant_id,id,current_snapshot_id)
    REFERENCES migo_booking.booking_snapshot(tenant_id,booking_id,id) DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE migo_booking.booking_snapshot
    ADD CONSTRAINT d3_court_required FOREIGN KEY (tenant_id,booking_id,id,required_court)
        REFERENCES migo_booking.snapshot_requirement(tenant_id,booking_id,snapshot_id,kind) DEFERRABLE INITIALLY DEFERRED,
    ADD CONSTRAINT d3_coach_required FOREIGN KEY (tenant_id,booking_id,id,required_coach)
        REFERENCES migo_booking.snapshot_requirement(tenant_id,booking_id,snapshot_id,kind) DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE migo_booking.snapshot_requirement ADD CONSTRAINT d3_requirement_filled
    FOREIGN KEY (tenant_id,booking_id,snapshot_id,id)
    REFERENCES migo_booking.allocation(tenant_id,booking_id,snapshot_id,requirement_id) DEFERRABLE INITIALLY DEFERRED;

-- В первом срезе нет API перехода/освобождения. История не изменяется руками; следующий Up добавит точные переходы.
CREATE FUNCTION migo_booking.reject_existing_change() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    RAISE check_violation USING MESSAGE='D3 ledger records are append-only', CONSTRAINT='d3_immutable_fact';
END;
$$;
REVOKE ALL ON FUNCTION migo_booking.reject_existing_change() FROM PUBLIC;

ALTER TABLE migo_booking.booking ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_booking.booking FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_booking.booking_snapshot ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_booking.booking_snapshot FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_booking.snapshot_requirement ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_booking.snapshot_requirement FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_booking.allocation ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_booking.allocation FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_tenant ON migo_booking.booking TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_tenant ON migo_booking.booking_snapshot TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_tenant ON migo_booking.snapshot_requirement TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_tenant ON migo_booking.allocation TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());

CREATE TRIGGER d3_immutable BEFORE UPDATE OR DELETE ON migo_booking.booking
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();
CREATE TRIGGER d3_immutable BEFORE UPDATE OR DELETE ON migo_booking.booking_snapshot
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();
CREATE TRIGGER d3_immutable BEFORE UPDATE OR DELETE ON migo_booking.snapshot_requirement
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();
CREATE TRIGGER d3_immutable BEFORE UPDATE OR DELETE ON migo_booking.allocation
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();
REVOKE ALL ON ALL TABLES IN SCHEMA migo_booking FROM PUBLIC;
