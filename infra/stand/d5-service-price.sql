-- Ordinary D5 only, on the empty disposable PG18 Stand after the D4 recorder.
DO $preflight$
BEGIN
    IF SESSION_USER <> 'migo_bootstrap' OR CURRENT_USER <> SESSION_USER OR current_database() <> 'migo_stand'
       OR inet_server_addr() IS NOT NULL OR inet_client_addr() IS NOT NULL OR current_setting('listen_addresses') <> ''
       OR current_setting('server_version_num')::int / 10000 <> 18
       OR coalesce(current_setting('migo.stand_run',true),'') NOT LIKE 'migo-stand-%'
       OR row_security_active('migo_d4_confirm.receipt'::regclass) THEN
        RAISE insufficient_privilege USING MESSAGE='D5 prices require the isolated PostgreSQL 18 stand';
    END IF;
    LOCK TABLE migo_d4_confirm.receipt IN ACCESS EXCLUSIVE MODE;
    IF EXISTS (SELECT FROM migo_d4_confirm.receipt) THEN
        RAISE check_violation USING MESSAGE='D5 price backfill is not supported', CONSTRAINT='d5_no_backfill';
    END IF;
END;
$preflight$;

SET LOCAL ROLE migo_owner;
CREATE TABLE migo_d5_availability.service_price (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    principal_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    checksum text COLLATE "C" NOT NULL CHECK (checksum ~ '^[0-9A-F]{64}$'),
    -- Exact canonical v1 document. jsonb would change the bytes bound by the receipt.
    payload text COLLATE "C" NOT NULL CHECK (octet_length(payload) BETWEEN 1 AND 65536),
    PRIMARY KEY (tenant_id,venue_id,booking_id,snapshot_id),
    CONSTRAINT d5_price_receipt FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id)
        REFERENCES migo_d4_confirm.receipt(tenant_id,venue_id,booking_id,snapshot_id)
);
ALTER TABLE migo_d5_availability.service_price ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d5_availability.service_price FORCE ROW LEVEL SECURITY;
REVOKE ALL ON migo_d5_availability.service_price FROM PUBLIC;
CREATE TRIGGER d5_price_immutable BEFORE UPDATE OR DELETE ON migo_d5_availability.service_price
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();

CREATE POLICY d5_price_read ON migo_d5_availability.service_price FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope()
       AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id')
       AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d5_price_append ON migo_d5_availability.service_price FOR INSERT TO migo_d4_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope()
       AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id')
       AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id')
       AND EXISTS (
           SELECT FROM migo_d4_confirm.receipt r
           WHERE (r.tenant_id,r.venue_id,r.principal_id,r.booking_id,r.snapshot_id)=
                 (service_price.tenant_id,service_price.venue_id,service_price.principal_id,
                  service_price.booking_id,service_price.snapshot_id)
             AND r.operation='confirm_booking' AND r.xmin=pg_current_xact_id()::xid));
GRANT SELECT (tenant_id,venue_id,principal_id,booking_id,snapshot_id,checksum,payload),
      INSERT (tenant_id,venue_id,principal_id,booking_id,snapshot_id,checksum,payload)
    ON migo_d5_availability.service_price TO migo_d4_writer;
RESET ROLE;
