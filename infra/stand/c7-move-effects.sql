-- Одноразовая схема Stand. Никаких рабочих ролей, транспорта, очереди доставки или произвольного payload.
CREATE SCHEMA migo_c7_effect;
REVOKE ALL ON SCHEMA migo_c7_effect FROM PUBLIC;

CREATE TABLE migo_c7_effect.audit_transition (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    booking_revision bigint NOT NULL CHECK (booking_revision > 1),
    event_kind text COLLATE "C" NOT NULL DEFAULT 'booking.item_moved' CHECK (event_kind = 'booking.item_moved'),
    event_version smallint NOT NULL DEFAULT 1 CHECK (event_version = 1),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant_id,venue_id,booking_id,booking_revision),
    FOREIGN KEY (tenant_id,venue_id,booking_id) REFERENCES migo_c1_read.booking(tenant_id,venue_id,id)
);
CREATE TABLE migo_c7_effect.outbox_event (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    booking_revision bigint NOT NULL CHECK (booking_revision > 1),
    event_kind text COLLATE "C" NOT NULL DEFAULT 'booking.item_moved' CHECK (event_kind = 'booking.item_moved'),
    event_version smallint NOT NULL DEFAULT 1 CHECK (event_version = 1),
    enqueued_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant_id,venue_id,booking_id,booking_revision),
    FOREIGN KEY (tenant_id,venue_id,booking_id,booking_revision)
        REFERENCES migo_c7_effect.audit_transition(tenant_id,venue_id,booking_id,booking_revision)
);
REVOKE ALL ON ALL TABLES IN SCHEMA migo_c7_effect FROM PUBLIC;
ALTER TABLE migo_c7_effect.audit_transition ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c7_effect.audit_transition FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_c7_effect.outbox_event ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c7_effect.outbox_event FORCE ROW LEVEL SECURITY;
CREATE POLICY scoped_effect ON migo_c7_effect.audit_transition TO migo_owner,migo_c2_writer,migo_c7_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'));
CREATE POLICY scoped_effect ON migo_c7_effect.outbox_event TO migo_owner,migo_c2_writer,migo_c7_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'));

GRANT USAGE ON SCHEMA migo_c7_effect TO migo_c2_writer,migo_c7_reader;
GRANT USAGE ON SCHEMA migo_catalog,migo_c3_receipt TO migo_c7_reader;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_c3_receipt.scope_uuid(text) TO migo_c7_reader;
-- Writer читает xmin только для stand-наблюдения, все данные этих двух таблиц перечислены выше и закрыты RLS.
GRANT SELECT, INSERT (tenant_id,venue_id,booking_id,booking_revision)
    ON migo_c7_effect.audit_transition,migo_c7_effect.outbox_event TO migo_c2_writer;
GRANT SELECT (tenant_id,venue_id,booking_id,booking_revision,event_kind,event_version,recorded_at)
    ON migo_c7_effect.audit_transition TO migo_c7_reader;
GRANT SELECT (tenant_id,venue_id,booking_id,booking_revision,event_kind,event_version,enqueued_at)
    ON migo_c7_effect.outbox_event TO migo_c7_reader;
