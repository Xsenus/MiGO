-- D4: только opt-in внутренний контракт права и успешной квитанции; D2 fixture не является зависимостью миграции.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_meta."__SessionStoreMigrationsHistory"') IS NULL
       OR pg_catalog.to_regclass('migo_meta."__BookingLedgerMigrationsHistory"') IS NULL THEN
        RAISE check_violation USING MESSAGE='D4 migration prerequisites are missing';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__SessionStoreMigrationsHistory" WHERE "MigrationId"='20261216000300_SessionStoreBaseline')
       OR NOT EXISTS (SELECT FROM migo_meta."__BookingLedgerMigrationsHistory" WHERE "MigrationId"='20261217000100_BookingLedgerBaseline') THEN
        RAISE check_violation USING MESSAGE='D4 migration prerequisites do not match';
    END IF;
END;
$$;

CREATE SCHEMA migo_d4_confirm;
REVOKE ALL ON SCHEMA migo_d4_confirm FROM PUBLIC;

CREATE TABLE migo_d4_confirm.venue_permission (
    tenant_id uuid NOT NULL,
    principal_id uuid NOT NULL,
    admission_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    permission_id uuid NOT NULL,
    granted_at timestamptz NOT NULL DEFAULT pg_catalog.clock_timestamp() CHECK (isfinite(granted_at)),
    revoked_at timestamptz CHECK (isfinite(revoked_at)),
    PRIMARY KEY (tenant_id,principal_id,admission_id,venue_id),
    UNIQUE (tenant_id,permission_id),
    FOREIGN KEY (tenant_id,principal_id,admission_id)
      REFERENCES migo_session_store.membership_admission(tenant_id,account_id,admission_id) ON DELETE RESTRICT,
    FOREIGN KEY (tenant_id,venue_id) REFERENCES migo_catalog.venue(tenant_id,id) ON DELETE RESTRICT
);
CREATE TRIGGER d4_revoke_only BEFORE UPDATE ON migo_d4_confirm.venue_permission
    FOR EACH ROW EXECUTE FUNCTION migo_session_store.one_way_revocation();
CREATE TRIGGER d4_keep_permission_history BEFORE DELETE ON migo_d4_confirm.venue_permission
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();

CREATE TABLE migo_d4_confirm.receipt (
    tenant_id uuid NOT NULL,
    principal_id uuid NOT NULL,
    operation text COLLATE "C" NOT NULL CHECK (operation='confirm_booking'),
    command_key text COLLATE "C" NOT NULL CHECK (command_key ~ '^[A-Za-z0-9_-]{1,64}$'),
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint)=32),
    venue_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    PRIMARY KEY (tenant_id,principal_id,operation,command_key),
    UNIQUE (tenant_id,booking_id),
    -- Резервируем durable success до DML в той же tx. Без точного снимка COMMIT невозможен.
    CONSTRAINT d4_receipt_exact_snapshot FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id)
      REFERENCES migo_booking.booking_snapshot(tenant_id,booking_id,id,venue_id) DEFERRABLE INITIALLY DEFERRED
);
CREATE TRIGGER d4_receipt_immutable BEFORE UPDATE OR DELETE ON migo_d4_confirm.receipt
    FOR EACH ROW EXECUTE FUNCTION migo_booking.reject_existing_change();

ALTER TABLE migo_d4_confirm.venue_permission ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d4_confirm.venue_permission FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d4_confirm.receipt ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d4_confirm.receipt FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_scope ON migo_d4_confirm.venue_permission TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_scope ON migo_d4_confirm.receipt TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
REVOKE ALL ON ALL TABLES IN SCHEMA migo_d4_confirm FROM PUBLIC;
