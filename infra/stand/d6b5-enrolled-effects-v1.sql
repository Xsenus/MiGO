-- Version 1, закрытый opt-in DDL только для собственного одноразового Stand. Никаких LOGIN/GRANT/автозапуска.
-- Глобальная проверка существующих записей не должна ложно пройти из-за FORCE RLS у migo_owner.
DO $$
BEGIN
    IF SESSION_USER<>'migo_bootstrap' OR CURRENT_USER<>SESSION_USER OR pg_catalog.current_database()<>'migo_stand'
       OR pg_catalog.inet_server_addr() IS NOT NULL OR pg_catalog.inet_client_addr() IS NOT NULL
       OR pg_catalog.current_setting('listen_addresses')<>'' OR
          coalesce(pg_catalog.current_setting('migo.stand_run',true),'') NOT LIKE 'migo-stand-%' THEN
        RAISE insufficient_privilege USING MESSAGE='D6B5 requires own sealed disposable stand';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_catalog.pg_constraint
            WHERE conrelid='migo_booking.booking'::regclass AND conname='d6b4b_enrolled_receipt'
              AND convalidated AND condeferrable AND condeferred)
       OR NOT EXISTS (SELECT FROM pg_catalog.pg_trigger
            WHERE tgrelid='migo_booking.booking'::regclass AND tgname='d6b4b_precommit'
              AND tgdeferrable AND tginitdeferred AND tgenabled='O') THEN
        RAISE check_violation USING MESSAGE='D6B5 requires the versioned D6B4B receipt and commit guard',
            CONSTRAINT='d6b5_requires_d6b4b';
    END IF;
END;
$$;
LOCK TABLE migo_d4_confirm.receipt IN ACCESS EXCLUSIVE MODE;
DO $$
BEGIN
    IF pg_catalog.row_security_active('migo_d4_confirm.receipt'::regclass) THEN
        RAISE insufficient_privilege USING MESSAGE='D6B5 requires an unfiltered stand preflight';
    END IF;
    IF EXISTS (SELECT FROM migo_d4_confirm.receipt WHERE operation='promote_enrolled_hold') THEN
        RAISE check_violation USING MESSAGE='D6B5 will not backfill older enrolled receipts',
            CONSTRAINT='d6b5_no_enrolled_backfill';
    END IF;
END;
$$;
SET LOCAL ROLE migo_owner;

CREATE SCHEMA migo_d6b5_effect;
REVOKE ALL ON SCHEMA migo_d6b5_effect FROM PUBLIC;

ALTER TABLE migo_d4_confirm.receipt ADD CONSTRAINT d6b5_receipt_exact_operation
    UNIQUE (tenant_id,venue_id,booking_id,snapshot_id,operation);

CREATE TABLE migo_d6b5_effect.audit_transition (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    event_kind text COLLATE "C" NOT NULL DEFAULT 'booking.enrolled_hold_confirmed'
        CHECK (event_kind='booking.enrolled_hold_confirmed'),
    event_version smallint NOT NULL DEFAULT 1 CHECK (event_version=1),
    recorded_at timestamptz NOT NULL DEFAULT pg_catalog.clock_timestamp() CHECK (isfinite(recorded_at)),
    receipt_operation text COLLATE "C" GENERATED ALWAYS AS ('promote_enrolled_hold'::text) STORED,
    CONSTRAINT d6b5_audit_identity PRIMARY KEY (tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version),
    CONSTRAINT d6b5_one_audit_per_receipt UNIQUE (tenant_id,venue_id,booking_id,snapshot_id),
    CONSTRAINT d6b5_audit_exact_receipt FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id,receipt_operation)
        REFERENCES migo_d4_confirm.receipt(tenant_id,venue_id,booking_id,snapshot_id,operation)
);

CREATE TABLE migo_d6b5_effect.outbox_event (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    event_kind text COLLATE "C" NOT NULL DEFAULT 'booking.enrolled_hold_confirmed'
        CHECK (event_kind='booking.enrolled_hold_confirmed'),
    event_version smallint NOT NULL DEFAULT 1 CHECK (event_version=1),
    recorded_at timestamptz NOT NULL DEFAULT pg_catalog.clock_timestamp() CHECK (isfinite(recorded_at)),
    CONSTRAINT d6b5_outbox_identity PRIMARY KEY (tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version),
    CONSTRAINT d6b5_outbox_exact_audit FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version)
        REFERENCES migo_d6b5_effect.audit_transition(tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version)
);
ALTER TABLE migo_d6b5_effect.audit_transition ADD CONSTRAINT d6b5_audit_requires_outbox
    FOREIGN KEY (tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version)
    REFERENCES migo_d6b5_effect.outbox_event(tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version)
    DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE migo_d4_confirm.receipt
    ADD COLUMN enrolled_effect_booking_id uuid GENERATED ALWAYS AS
        (CASE WHEN operation='promote_enrolled_hold' THEN booking_id END) STORED,
    ADD CONSTRAINT d6b5_receipt_requires_audit
        FOREIGN KEY (tenant_id,venue_id,enrolled_effect_booking_id,snapshot_id)
        REFERENCES migo_d6b5_effect.audit_transition(tenant_id,venue_id,booking_id,snapshot_id)
        DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE migo_d6b5_effect.audit_transition ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d6b5_effect.audit_transition FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d6b5_effect.outbox_event ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d6b5_effect.outbox_event FORCE ROW LEVEL SECURITY;
REVOKE ALL ON ALL TABLES IN SCHEMA migo_d6b5_effect FROM PUBLIC;

CREATE FUNCTION migo_d6b5_effect.reject_change() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    RAISE check_violation USING MESSAGE='D6B5 typed effects are append only', CONSTRAINT='d6b5_immutable';
END;
$$;
REVOKE ALL ON FUNCTION migo_d6b5_effect.reject_change() FROM PUBLIC;
CREATE TRIGGER d6b5_immutable BEFORE UPDATE OR DELETE ON migo_d6b5_effect.audit_transition
    FOR EACH ROW EXECUTE FUNCTION migo_d6b5_effect.reject_change();
CREATE TRIGGER d6b5_immutable BEFORE UPDATE OR DELETE ON migo_d6b5_effect.outbox_event
    FOR EACH ROW EXECUTE FUNCTION migo_d6b5_effect.reject_change();
