-- D6B4B v1: только opt-in DDL отдельной одноразовой пробы. Нет LOGIN, GRANT или автозапуска.
DO $$
BEGIN
    IF NOT EXISTS (SELECT FROM migo_meta."__BookingHoldHolderMigrationsHistory"
                   WHERE "MigrationId"='20261217000600_BookingHoldHolder')
       OR NOT EXISTS (SELECT FROM migo_meta."__AvailabilityPolicyMigrationsHistory"
                      WHERE "MigrationId"='20261217000300_AvailabilityPolicyBaseline')
       OR NOT EXISTS (SELECT FROM pg_catalog.pg_constraint
            WHERE conrelid='migo_d4_confirm.receipt'::regclass AND conname='d6_receipt_requires_confirmed'
              AND convalidated AND condeferrable AND condeferred)
       OR NOT EXISTS (SELECT FROM pg_catalog.pg_constraint
            WHERE conrelid='migo_booking.booking'::regclass AND conname='d6b_promotion_requires_receipt'
              AND convalidated AND condeferrable AND condeferred) THEN
        RAISE check_violation USING MESSAGE='D6B4B requires the versioned exact enrolled ledger and availability';
    END IF;
END;
$$;

ALTER TABLE migo_d4_confirm.receipt
    DROP CONSTRAINT receipt_operation_check,
    ADD COLUMN enrolled_policy_revision bigint,
    ADD CONSTRAINT d6b4b_operation_contract CHECK (
        (operation='confirm_booking' AND enrolled_policy_revision IS NULL)
        OR (operation='promote_enrolled_hold' AND enrolled_policy_revision IS NOT NULL AND enrolled_policy_revision>0)),
    ADD CONSTRAINT d6b4b_exact_holder_operation UNIQUE (tenant_id,booking_id,principal_id,operation),
    ADD CONSTRAINT d6b4b_published_policy FOREIGN KEY (tenant_id,venue_id,enrolled_policy_revision)
        REFERENCES migo_d5_availability.publication(tenant_id,venue_id,revision) ON DELETE RESTRICT;
ALTER TABLE migo_booking.booking
    ADD COLUMN enrolled_promotion_booking_id uuid GENERATED ALWAYS AS
        (CASE WHEN promoted_at IS NOT NULL AND holder_account_id IS NOT NULL THEN id END) STORED,
    ADD COLUMN enrolled_promotion_operation text COLLATE "C" GENERATED ALWAYS AS ('promote_enrolled_hold'::text) STORED,
    ADD CONSTRAINT d6b4b_enrolled_receipt FOREIGN KEY
        (tenant_id,enrolled_promotion_booking_id,holder_account_id,enrolled_promotion_operation)
        REFERENCES migo_d4_confirm.receipt(tenant_id,booking_id,principal_id,operation)
        DEFERRABLE INITIALLY DEFERRED;

-- Определение D6B2 меняется только в opt-in базе пробы. Не GUC и не LOGIN может пройти этот trigger.
CREATE OR REPLACE FUNCTION migo_booking.guard_hold_holder() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='INSERT' THEN
        IF NEW.state<>'held' AND pg_catalog.num_nonnulls(NEW.holder_account_id,NEW.holder_admission_id,NEW.holder_venue_id)>0 THEN
            RAISE check_violation USING MESSAGE='only a newly created hold can be enrolled',
                CONSTRAINT='d6b2_holder_insert_only';
        END IF;
        RETURN NEW;
    END IF;
    IF (NEW.holder_account_id,NEW.holder_admission_id,NEW.holder_venue_id)
       IS DISTINCT FROM (OLD.holder_account_id,OLD.holder_admission_id,OLD.holder_venue_id) THEN
        RAISE check_violation USING MESSAGE='hold holder scope is immutable from creation',
            CONSTRAINT='d6b2_immutable_holder';
    END IF;
    IF OLD.holder_account_id IS NOT NULL AND OLD.state='held' AND NEW.state='confirmed'
       AND CURRENT_USER<>'migo_d6b4b_write_guard' THEN
        RAISE check_violation USING MESSAGE='enrolled hold promotion requires the sealed stand executor',
            CONSTRAINT='d6b4b_executor_only';
    END IF;
    RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION migo_booking.guard_hold_holder() FROM PUBLIC;

CREATE FUNCTION migo_d4_confirm.guard_enrolled_operation() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF (NEW.operation='promote_enrolled_hold') IS DISTINCT FROM (CURRENT_USER='migo_d6b4b_write_guard') THEN
        RAISE insufficient_privilege USING MESSAGE='receipt operation unavailable for current database role';
    END IF;
    RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION migo_d4_confirm.guard_enrolled_operation() FROM PUBLIC;
CREATE TRIGGER d6b4b_receipt_operation BEFORE INSERT ON migo_d4_confirm.receipt
    FOR EACH ROW EXECUTE FUNCTION migo_d4_confirm.guard_enrolled_operation();
