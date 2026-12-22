-- D6B2: только явный Up над D1 + D6B1. Не создаёт runtime роли, права записи или политики авторизации.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_meta."__BookingHoldPromotionMigrationsHistory"') IS NULL
       OR pg_catalog.to_regclass('migo_meta."__SessionStoreMigrationsHistory"') IS NULL
       OR pg_catalog.to_regclass('migo_session_store.membership_admission') IS NULL THEN
        RAISE check_violation USING MESSAGE='D6B2 requires the versioned D1 and D6B1';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__BookingHoldPromotionMigrationsHistory"
                   WHERE "MigrationId"='20261217000500_BookingHoldPromotion')
       OR NOT EXISTS (SELECT FROM migo_meta."__SessionStoreMigrationsHistory"
                      WHERE "MigrationId"='20261216000300_SessionStoreBaseline') THEN
        RAISE check_violation USING MESSAGE='D6B2 requires the accepted D1 and D6B1 versions';
    END IF;
END;
$$;

-- Записывается только на исходном INSERT enrolled hold. Старые брони намеренно получают три NULL.
ALTER TABLE migo_booking.booking
    ADD COLUMN holder_account_id uuid,
    ADD COLUMN holder_admission_id uuid,
    ADD COLUMN holder_venue_id uuid,
    ADD CONSTRAINT d6b2_complete_holder CHECK (pg_catalog.num_nonnulls(holder_account_id,holder_admission_id,holder_venue_id) IN (0,3)),
    ADD CONSTRAINT d6b2_holder_admission FOREIGN KEY (tenant_id,holder_account_id,holder_admission_id)
        REFERENCES migo_session_store.membership_admission(tenant_id,account_id,admission_id) ON DELETE RESTRICT,
    ADD CONSTRAINT d6b2_holder_exact_snapshot FOREIGN KEY (tenant_id,id,current_snapshot_id,holder_venue_id)
        REFERENCES migo_booking.booking_snapshot(tenant_id,booking_id,id,venue_id) DEFERRABLE INITIALLY DEFERRED;

CREATE FUNCTION migo_booking.guard_hold_holder() RETURNS trigger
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
    -- До отдельной holder-aware команды D6B1 не может выдать успех для enrolled hold.
    -- Истечение не проверяет сегодняшнее участие держателя: revoked holder не запирает ресурсы навсегда.
    IF OLD.holder_account_id IS NOT NULL AND OLD.state='held' AND NEW.state='confirmed' THEN
        RAISE check_violation USING MESSAGE='enrolled hold promotion requires the future authorized path',
            CONSTRAINT='d6b2_enrolled_promotion_closed';
    END IF;
    RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION migo_booking.guard_hold_holder() FROM PUBLIC;
-- Сначала специализированный holder guard, затем прежний d6_guard_booking.
CREATE TRIGGER d6_00_hold_holder BEFORE INSERT OR UPDATE ON migo_booking.booking
    FOR EACH ROW EXECUTE FUNCTION migo_booking.guard_hold_holder();
