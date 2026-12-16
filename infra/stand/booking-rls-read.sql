-- Только фикстура 105-05B в одноразовом кластере check_catalog, не миграция.
CREATE SCHEMA booking_read_probe;
REVOKE ALL ON SCHEMA booking_read_probe FROM PUBLIC;

CREATE TABLE booking_read_probe.booking (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    id uuid NOT NULL,
    starts_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL CHECK (ends_at > starts_at),
    PRIMARY KEY (tenant_id, venue_id, id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_catalog.venue (tenant_id, id)
);

ALTER TABLE booking_read_probe.booking ENABLE ROW LEVEL SECURITY;
ALTER TABLE booking_read_probe.booking FORCE ROW LEVEL SECURITY;
CREATE POLICY fixture_tenant ON booking_read_probe.booking TO migo_owner, migo_api
    USING (tenant_id = migo_catalog.tenant_scope())
    WITH CHECK (tenant_id = migo_catalog.tenant_scope());
REVOKE ALL ON booking_read_probe.booking FROM PUBLIC;
GRANT USAGE ON SCHEMA booking_read_probe TO migo_api;
GRANT SELECT ON booking_read_probe.booking TO migo_api;

SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000001';
INSERT INTO booking_read_probe.booking
SELECT migo_catalog.tenant_scope(), '20000000-0000-0000-0000-000000000001',
       id, begins, begins + INTERVAL '1 hour'
FROM (VALUES
    ('40000000-0000-0000-0000-000000000001'::uuid, '2030-01-02 10:00+00'::timestamptz),
    ('40000000-0000-0000-0000-000000000002'::uuid, '2030-01-02 11:00+00'::timestamptz)
) AS a1(id, begins);

-- A2 превышает общий предел кандидатов и сортируется раньше A1. Фильтр площадки нужен до LIMIT.
INSERT INTO booking_read_probe.booking
SELECT migo_catalog.tenant_scope(), '20000000-0000-0000-0000-000000000002',
       ('41000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid,
       '2030-01-02 08:00+00', '2030-01-02 09:00+00'
FROM generate_series(1, 258) AS seq(n);

SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000002';
INSERT INTO booking_read_probe.booking
SELECT migo_catalog.tenant_scope(), '20000000-0000-0000-0000-000000000001',
       id, begins, begins + INTERVAL '1 hour'
FROM (VALUES
    ('40000000-0000-0000-0000-000000000001'::uuid, '2030-01-02 14:00+00'::timestamptz),
    ('40000000-0000-0000-0000-000000000003'::uuid, '2030-01-02 15:00+00'::timestamptz)
) AS b1(id, begins);
