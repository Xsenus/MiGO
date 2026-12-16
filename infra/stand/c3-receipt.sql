-- Синтетический SQL-контракт durable результата одной команды, не продуктовая миграция.
CREATE SCHEMA migo_c3_receipt;
REVOKE ALL ON SCHEMA migo_c3_receipt FROM PUBLIC;

ALTER TABLE migo_c1_read.booking ADD COLUMN revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0);
CREATE FUNCTION migo_c3_receipt.bump_booking_revision() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    NEW.revision := OLD.revision + 1;
    RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION migo_c3_receipt.bump_booking_revision() FROM PUBLIC;
CREATE TRIGGER c3_booking_revision BEFORE UPDATE ON migo_c1_read.booking
    FOR EACH ROW EXECUTE FUNCTION migo_c3_receipt.bump_booking_revision();

CREATE FUNCTION migo_c3_receipt.scope_uuid(setting_name text) RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
    SELECT CASE WHEN pg_input_is_valid(value, 'uuid') THEN value::uuid ELSE NULL END
    FROM (SELECT NULLIF(current_setting(setting_name, true), '') AS value) scope
$$;
REVOKE ALL ON FUNCTION migo_c3_receipt.scope_uuid(text) FROM PUBLIC;

CREATE TABLE migo_c3_receipt.move_receipt (
    tenant_id uuid NOT NULL,
    principal_id uuid NOT NULL,
    operation text COLLATE "C" NOT NULL CHECK (operation = 'move_booking_item'),
    command_key text COLLATE "C" NOT NULL CHECK (command_key ~ '^[A-Za-z0-9_-]{1,64}$'),
    venue_id uuid NOT NULL,
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
    booking_id uuid NOT NULL,
    item_id uuid NOT NULL,
    resulting_revision bigint NOT NULL CHECK (resulting_revision > 1),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant_id, principal_id, operation, command_key),
    FOREIGN KEY (tenant_id, principal_id) REFERENCES migo_c1_read.membership(tenant_id, account_id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_c1_read.venue_calendar_projection(tenant_id, venue_id)
);
ALTER TABLE migo_c3_receipt.move_receipt ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c3_receipt.move_receipt FORCE ROW LEVEL SECURITY;
CREATE POLICY scoped_receipt ON migo_c3_receipt.move_receipt TO migo_owner,migo_c2_writer
    USING (tenant_id = migo_catalog.tenant_scope()
           AND principal_id = migo_c3_receipt.scope_uuid('migo.c3_principal_id')
           AND venue_id = migo_c3_receipt.scope_uuid('migo.c3_venue_id'))
    WITH CHECK (tenant_id = migo_catalog.tenant_scope()
           AND principal_id = migo_c3_receipt.scope_uuid('migo.c3_principal_id')
           AND venue_id = migo_c3_receipt.scope_uuid('migo.c3_venue_id'));
REVOKE ALL ON migo_c3_receipt.move_receipt FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_c3_receipt TO migo_c2_writer;
GRANT EXECUTE ON FUNCTION migo_c3_receipt.scope_uuid(text) TO migo_c2_writer;
GRANT SELECT, INSERT (tenant_id, principal_id, operation, command_key, venue_id, fingerprint,
                     booking_id, item_id, resulting_revision) ON migo_c3_receipt.move_receipt TO migo_c2_writer;
