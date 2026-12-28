-- Isolated D4 stand only. Install in one transaction on a fresh, empty D4 profile.
DO $preflight$
BEGIN
    IF SESSION_USER <> 'migo_bootstrap' OR CURRENT_USER <> SESSION_USER OR current_database() <> 'migo_stand'
       OR inet_server_addr() IS NOT NULL OR inet_client_addr() IS NOT NULL OR current_setting('listen_addresses') <> ''
       OR current_setting('server_version_num')::int / 10000 <> 18
       OR coalesce(current_setting('migo.stand_run',true),'') NOT LIKE 'migo-stand-%'
       OR row_security_active('migo_d4_confirm.receipt'::regclass) THEN
        RAISE insufficient_privilege USING MESSAGE='D4 effects require the isolated PostgreSQL 18 stand';
    END IF;
    LOCK TABLE migo_d4_confirm.receipt IN ACCESS EXCLUSIVE MODE;
    IF EXISTS (SELECT FROM migo_d4_confirm.receipt) THEN
        RAISE check_violation USING MESSAGE='D4 cannot reconstruct historical effects', CONSTRAINT='d4_no_backfill';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid='migo_d4_confirm.receipt'::regclass
        AND conname='d4_receipt_exact_snapshot' AND confrelid='migo_booking.booking_snapshot'::regclass
        AND convalidated AND condeferrable AND condeferred AND contype='f') THEN
        RAISE check_violation USING MESSAGE='D4 receipt prerequisite missing';
    END IF;
END;
$preflight$;

CREATE ROLE migo_d4_recorder NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
SET LOCAL ROLE migo_owner;
CREATE SCHEMA migo_d4_effect;
REVOKE ALL ON SCHEMA migo_d4_effect FROM PUBLIC;

ALTER TABLE migo_d4_confirm.receipt ADD CONSTRAINT d4_receipt_effect_identity
    UNIQUE (tenant_id,venue_id,booking_id,snapshot_id);

CREATE TABLE migo_d4_effect.audit_transition (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    event_kind text COLLATE "C" NOT NULL DEFAULT 'booking.confirmed' CHECK (event_kind='booking.confirmed'),
    event_version smallint NOT NULL DEFAULT 1 CHECK (event_version=1),
    recorded_at timestamptz NOT NULL CHECK (isfinite(recorded_at)),
    PRIMARY KEY (tenant_id,venue_id,booking_id,snapshot_id),
    CONSTRAINT d4_audit_receipt FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id)
        REFERENCES migo_d4_confirm.receipt(tenant_id,venue_id,booking_id,snapshot_id)
);
CREATE TABLE migo_d4_effect.outbox_event (
    LIKE migo_d4_effect.audit_transition INCLUDING DEFAULTS INCLUDING CONSTRAINTS,
    PRIMARY KEY (tenant_id,venue_id,booking_id,snapshot_id),
    CONSTRAINT d4_outbox_audit FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id)
        REFERENCES migo_d4_effect.audit_transition(tenant_id,venue_id,booking_id,snapshot_id)
);
ALTER TABLE migo_d4_confirm.receipt ADD CONSTRAINT d4_receipt_requires_audit
    FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id)
    REFERENCES migo_d4_effect.audit_transition(tenant_id,venue_id,booking_id,snapshot_id)
    DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE migo_d4_effect.audit_transition ADD CONSTRAINT d4_audit_requires_outbox
    FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id)
    REFERENCES migo_d4_effect.outbox_event(tenant_id,venue_id,booking_id,snapshot_id)
    DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE migo_d4_effect.audit_transition ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d4_effect.audit_transition FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d4_effect.outbox_event ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d4_effect.outbox_event FORCE ROW LEVEL SECURITY;
REVOKE ALL ON ALL TABLES IN SCHEMA migo_d4_effect FROM PUBLIC;
CREATE TRIGGER d4_immutable BEFORE UPDATE OR DELETE ON migo_d4_effect.audit_transition
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();
CREATE TRIGGER d4_immutable BEFORE UPDATE OR DELETE ON migo_d4_effect.outbox_event
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();

GRANT USAGE ON SCHEMA migo_d4_effect TO migo_d4_recorder;
GRANT INSERT (tenant_id,venue_id,booking_id,snapshot_id,recorded_at)
    ON migo_d4_effect.audit_transition,migo_d4_effect.outbox_event TO migo_d4_recorder;
CREATE POLICY d4_append ON migo_d4_effect.audit_transition FOR INSERT TO migo_d4_recorder
    WITH CHECK (SESSION_USER='migo_d4_writer' AND tenant_id::text=current_setting('migo.tenant_id',true)
                AND venue_id::text=current_setting('migo.d4_venue_id',true));
CREATE POLICY d4_append ON migo_d4_effect.outbox_event FOR INSERT TO migo_d4_recorder
    WITH CHECK (SESSION_USER='migo_d4_writer' AND tenant_id::text=current_setting('migo.tenant_id',true)
                AND venue_id::text=current_setting('migo.d4_venue_id',true));

-- The recorder has no SELECT privileges. All identity fields come from the inserted receipt.
CREATE FUNCTION migo_d4_effect.record_confirm() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $record$
DECLARE
    recorded timestamptz := pg_catalog.clock_timestamp();
BEGIN
    IF SESSION_USER <> 'migo_d4_writer' OR TG_TABLE_SCHEMA <> 'migo_d4_confirm' OR TG_TABLE_NAME <> 'receipt'
       OR TG_OP <> 'INSERT' OR TG_WHEN <> 'AFTER' OR NEW.operation <> 'confirm_booking'
       OR NEW.principal_id::text IS DISTINCT FROM pg_catalog.current_setting('migo.session_subject_id',true) THEN
        RAISE insufficient_privilege USING MESSAGE='Unexpected D4 receipt context';
    END IF;
    INSERT INTO migo_d4_effect.audit_transition (tenant_id,venue_id,booking_id,snapshot_id,recorded_at)
        VALUES (NEW.tenant_id,NEW.venue_id,NEW.booking_id,NEW.snapshot_id,recorded);
    INSERT INTO migo_d4_effect.outbox_event (tenant_id,venue_id,booking_id,snapshot_id,recorded_at)
        VALUES (NEW.tenant_id,NEW.venue_id,NEW.booking_id,NEW.snapshot_id,recorded);
    RETURN NULL;
END;
$record$;
REVOKE ALL ON FUNCTION migo_d4_effect.record_confirm() FROM PUBLIC;
CREATE TRIGGER d4_record_confirm AFTER INSERT ON migo_d4_confirm.receipt
    FOR EACH ROW EXECUTE FUNCTION migo_d4_effect.record_confirm();
RESET ROLE;
ALTER FUNCTION migo_d4_effect.record_confirm() OWNER TO migo_d4_recorder;
