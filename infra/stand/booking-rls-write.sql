-- Выполняется только владельцем в одноразовом кластере проверки, не миграция.
CREATE SCHEMA booking_write_probe;
REVOKE ALL ON SCHEMA booking_write_probe FROM PUBLIC;

CREATE FUNCTION booking_write_probe.tenant_scope() RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE WHEN pg_input_is_valid(value, 'uuid') THEN value::uuid ELSE NULL END
    FROM (SELECT NULLIF(current_setting('migo.b3_tenant_id', true), '') AS value) scope
$$;
REVOKE ALL ON FUNCTION booking_write_probe.tenant_scope() FROM PUBLIC;

CREATE TABLE booking_write_probe.item (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    id integer NOT NULL CHECK (id > 0),
    PRIMARY KEY (tenant_id, venue_id, id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_catalog.venue (tenant_id, id)
);
CREATE TABLE booking_write_probe.booking (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    id integer NOT NULL CHECK (id > 0),
    item_id integer NOT NULL,
    PRIMARY KEY (tenant_id, venue_id, id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_catalog.venue (tenant_id, id),
    CONSTRAINT fk_b3_booking_item
        FOREIGN KEY (tenant_id, venue_id, item_id) REFERENCES booking_write_probe.item (tenant_id, venue_id, id)
);
ALTER TABLE booking_write_probe.item ENABLE ROW LEVEL SECURITY;
ALTER TABLE booking_write_probe.item FORCE ROW LEVEL SECURITY;
ALTER TABLE booking_write_probe.booking ENABLE ROW LEVEL SECURITY;
ALTER TABLE booking_write_probe.booking FORCE ROW LEVEL SECURITY;

CREATE POLICY item_fixture_owner ON booking_write_probe.item TO migo_owner
    USING (tenant_id = booking_write_probe.tenant_scope())
    WITH CHECK (tenant_id = booking_write_probe.tenant_scope());
CREATE POLICY booking_fixture_scope ON booking_write_probe.booking TO migo_owner, migo_b3_writer
    USING (tenant_id = booking_write_probe.tenant_scope())
    WITH CHECK (tenant_id = booking_write_probe.tenant_scope());

REVOKE ALL ON ALL TABLES IN SCHEMA booking_write_probe FROM PUBLIC;
GRANT USAGE ON SCHEMA booking_write_probe TO migo_b3_writer;
GRANT EXECUTE ON FUNCTION booking_write_probe.tenant_scope() TO migo_b3_writer;
GRANT SELECT, UPDATE (item_id) ON booking_write_probe.booking TO migo_b3_writer;

-- A1, A2 и B1 имеют одинаковый локальный ID брони; эл-ты 3 и 4 существуют только в A2 и B1.
SET LOCAL migo.b3_tenant_id = '10000000-0000-0000-0000-000000000001';
INSERT INTO booking_write_probe.item VALUES
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 1),
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 2),
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000002', 1),
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000002', 3);
INSERT INTO booking_write_probe.booking VALUES
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 1, 1),
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 2, 1),
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000002', 1, 3);

SET LOCAL migo.b3_tenant_id = '10000000-0000-0000-0000-000000000002';
INSERT INTO booking_write_probe.item VALUES
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 1),
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 4);
INSERT INTO booking_write_probe.booking VALUES
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 1, 1),
  (booking_write_probe.tenant_scope(), '20000000-0000-0000-0000-000000000001', 2, 4);
