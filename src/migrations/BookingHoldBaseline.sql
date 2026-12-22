-- D6A opt-in над D3. Единственная книга ресурсов и её GiST остаются на месте.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_meta."__BookingLedgerMigrationsHistory"') IS NULL THEN
        RAISE check_violation USING MESSAGE='D6 requires the D3 ledger';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__BookingLedgerMigrationsHistory"
                   WHERE "MigrationId"='20261217000100_BookingLedgerBaseline') THEN
        RAISE check_violation USING MESSAGE='D6 requires the D3 version';
    END IF;
END;
$$;

ALTER TABLE migo_booking.booking
    DROP CONSTRAINT booking_state_check,
    ADD COLUMN expires_at timestamptz,
    ADD COLUMN expired_at timestamptz,
    ADD COLUMN allocation_state text GENERATED ALWAYS AS (
        CASE WHEN state='expired' THEN 'released' ELSE state END
    ) STORED NOT NULL,
    ADD CONSTRAINT d6_booking_state CHECK (
        (state='confirmed' AND expires_at IS NULL AND expired_at IS NULL)
        OR (state='held' AND expires_at IS NOT NULL AND isfinite(expires_at) AND expired_at IS NULL)
        OR (state='expired' AND expires_at IS NOT NULL AND isfinite(expires_at)
                           AND expired_at IS NOT NULL AND isfinite(expired_at) AND expired_at>=expires_at)),
    ADD CONSTRAINT d6_booking_snapshot_state UNIQUE (tenant_id,id,current_snapshot_id,allocation_state);

ALTER TABLE migo_booking.allocation
    DROP CONSTRAINT allocation_state_check,
    ADD CONSTRAINT d6_allocation_state CHECK (state IN ('held','confirmed','released')),
    ADD CONSTRAINT d6_allocation_follows_booking FOREIGN KEY (tenant_id,booking_id,snapshot_id,state)
        REFERENCES migo_booking.booking(tenant_id,id,current_snapshot_id,allocation_state)
        DEFERRABLE INITIALLY DEFERRED;

-- Неполный комплект нельзя ни создать, ни освободить: прежние D3 deferred FK остаются,
-- а новый deferred FK требует того же состояния у всех строк точного текущего снимка.
CREATE FUNCTION migo_booking.guard_hold_booking() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
DECLARE observed timestamptz;
BEGIN
    IF TG_OP='INSERT' THEN
        IF NEW.state='confirmed' OR (NEW.state='held' AND NEW.expires_at>pg_catalog.clock_timestamp()) THEN
            RETURN NEW;
        END IF;
    ELSIF TG_OP='UPDATE' AND OLD.state='held' AND NEW.state='expired'
          AND (NEW.tenant_id,NEW.id,NEW.current_snapshot_id,NEW.expires_at)
              IS NOT DISTINCT FROM (OLD.tenant_id,OLD.id,OLD.current_snapshot_id,OLD.expires_at)
          AND NEW.expired_at IS NULL THEN
        observed := pg_catalog.clock_timestamp();
        IF observed>=OLD.expires_at THEN
            NEW.expired_at := observed;
            RETURN NEW;
        END IF;
    END IF;
    RAISE check_violation USING MESSAGE='D6 booking history is immutable outside hold expiry',
        CONSTRAINT='d6_hold_booking_transition';
END;
$$;

CREATE FUNCTION migo_booking.guard_hold_allocation() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='UPDATE' AND OLD.state='held' AND NEW.state='released'
       AND (NEW.tenant_id,NEW.id,NEW.venue_id,NEW.resource_id,NEW.kind,NEW.during,NEW.booking_id,NEW.snapshot_id,NEW.requirement_id)
           IS NOT DISTINCT FROM
           (OLD.tenant_id,OLD.id,OLD.venue_id,OLD.resource_id,OLD.kind,OLD.during,OLD.booking_id,OLD.snapshot_id,OLD.requirement_id)
       THEN
        RETURN NEW;
    END IF;
    RAISE check_violation USING MESSAGE='D6 allocation history is immutable outside hold expiry',
        CONSTRAINT='d6_hold_allocation_transition';
END;
$$;
REVOKE ALL ON FUNCTION migo_booking.guard_hold_booking(),migo_booking.guard_hold_allocation() FROM PUBLIC;

DROP TRIGGER d3_immutable ON migo_booking.booking;
DROP TRIGGER d3_immutable ON migo_booking.allocation;
CREATE TRIGGER d6_guard_booking BEFORE INSERT OR UPDATE OR DELETE ON migo_booking.booking
    FOR EACH ROW EXECUTE FUNCTION migo_booking.guard_hold_booking();
CREATE TRIGGER d6_guard_allocation BEFORE UPDATE OR DELETE ON migo_booking.allocation
    FOR EACH ROW EXECUTE FUNCTION migo_booking.guard_hold_allocation();

-- При D4 first success receipt должен по-прежнему ссылаться только на подтверждение. Без D4 отдельная D6
-- установка не создаёт таблицу квитанций и не выдумывает разрешения Confirm. Два opt-in CLI сериализуются.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_d4_confirm.receipt') IS NULL THEN
        IF pg_catalog.to_regnamespace('migo_d4_confirm') IS NOT NULL THEN
            RAISE check_violation USING MESSAGE='D6 refuses incomplete D4 schema';
        END IF;
        RETURN;
    END IF;
    IF pg_catalog.to_regclass('migo_meta."__ConfirmLedgerMigrationsHistory"') IS NULL THEN
        RAISE check_violation USING MESSAGE='D6 refuses incomplete D4 history';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__ConfirmLedgerMigrationsHistory"
                   WHERE "MigrationId"='20261217000200_ConfirmLedgerBaseline') THEN
        RAISE check_violation USING MESSAGE='D6 requires the recorded D4 version when receipts exist';
    END IF;
    ALTER TABLE migo_d4_confirm.receipt
        ADD COLUMN required_booking_state text GENERATED ALWAYS AS ('confirmed'::text) STORED NOT NULL,
        ADD CONSTRAINT d6_receipt_requires_confirmed
            FOREIGN KEY (tenant_id,booking_id,snapshot_id,required_booking_state)
            REFERENCES migo_booking.booking(tenant_id,id,current_snapshot_id,allocation_state)
            DEFERRABLE INITIALLY DEFERRED;
END;
$$;
