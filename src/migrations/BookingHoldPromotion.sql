-- D6B: самостоятельный opt-in поверх уже объединённых D3/D4/D6A. Никаких новых рабочих ACL.
DO $$
BEGIN
    IF pg_catalog.to_regclass('migo_meta."__BookingHoldMigrationsHistory"') IS NULL
       OR pg_catalog.to_regclass('migo_d4_confirm.receipt') IS NULL THEN
        RAISE check_violation USING MESSAGE='D6B requires D4 and D6A';
    END IF;
    IF NOT EXISTS (SELECT FROM migo_meta."__BookingHoldMigrationsHistory"
                   WHERE "MigrationId"='20261217000400_BookingHoldBaseline')
       OR NOT EXISTS (
           -- Та же строгая compatibility форма, что у D4 CLI после D6A:
           -- одного имени, таблиц и deferred флагов недостаточно.
           SELECT FROM pg_catalog.pg_constraint c
           JOIN pg_catalog.pg_attribute a ON a.attrelid=c.conrelid AND a.attname='required_booking_state'
           JOIN pg_catalog.pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
           WHERE c.conrelid='migo_d4_confirm.receipt'::regclass AND c.confrelid='migo_booking.booking'::regclass
             AND c.conname='d6_receipt_requires_confirmed' AND c.convalidated AND c.condeferrable AND c.condeferred
             AND a.attnotnull AND a.attgenerated='s'
             AND pg_catalog.pg_get_expr(d.adbin,d.adrelid)=$constant$'confirmed'::text$constant$
             AND pg_catalog.pg_get_constraintdef(c.oid,false)=
                 'FOREIGN KEY (tenant_id, booking_id, snapshot_id, required_booking_state) REFERENCES migo_booking.booking(tenant_id, id, current_snapshot_id, allocation_state) DEFERRABLE INITIALLY DEFERRED'
       ) THEN
        RAISE check_violation USING MESSAGE='D6B requires the exact D6A/D4 receipt boundary';
    END IF;
END;
$$;

ALTER TABLE migo_booking.booking
    DROP CONSTRAINT d6_booking_state,
    ADD COLUMN promoted_at timestamptz,
    ADD COLUMN promotion_receipt_booking_id uuid GENERATED ALWAYS AS (
        CASE WHEN promoted_at IS NOT NULL THEN id END
    ) STORED,
    ADD CONSTRAINT d6b_booking_state CHECK (
        (state='confirmed' AND expired_at IS NULL AND (
            (expires_at IS NULL AND promoted_at IS NULL)
            OR (expires_at IS NOT NULL AND isfinite(expires_at) AND promoted_at IS NOT NULL
                AND isfinite(promoted_at) AND promoted_at<expires_at)))
        OR (state='held' AND expires_at IS NOT NULL AND isfinite(expires_at) AND expired_at IS NULL AND promoted_at IS NULL)
        OR (state='expired' AND expires_at IS NOT NULL AND isfinite(expires_at) AND expired_at IS NOT NULL
            AND isfinite(expired_at) AND expired_at>=expires_at AND promoted_at IS NULL)),
    -- D6A обратное направление already связывает receipt с точным текущим confirmed snapshot.
    ADD CONSTRAINT d6b_promotion_requires_receipt FOREIGN KEY (tenant_id,promotion_receipt_booking_id)
        REFERENCES migo_d4_confirm.receipt(tenant_id,booking_id) DEFERRABLE INITIALLY DEFERRED;

CREATE OR REPLACE FUNCTION migo_booking.guard_hold_booking() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
DECLARE observed timestamptz;
BEGIN
    IF TG_OP='INSERT' THEN
        IF NEW.promoted_at IS NULL AND NEW.expired_at IS NULL AND
            ((NEW.state='confirmed' AND NEW.expires_at IS NULL)
            OR (NEW.state='held' AND NEW.expires_at>pg_catalog.clock_timestamp())) THEN
            RETURN NEW;
        END IF;
    ELSIF TG_OP='UPDATE' AND OLD.state='held' AND NEW.state IN ('expired','confirmed')
          AND (NEW.tenant_id,NEW.id,NEW.current_snapshot_id,NEW.expires_at)
              IS NOT DISTINCT FROM (OLD.tenant_id,OLD.id,OLD.current_snapshot_id,OLD.expires_at)
          AND NEW.expired_at IS NULL AND NEW.promoted_at IS NULL THEN
        observed := pg_catalog.clock_timestamp();
        IF NEW.state='expired' AND observed>=OLD.expires_at THEN
            NEW.expired_at := observed;
            RETURN NEW;
        ELSIF NEW.state='confirmed' AND observed<OLD.expires_at THEN
            NEW.promoted_at := observed;
            RETURN NEW;
        END IF;
    END IF;
    RAISE check_violation USING MESSAGE='D6 hold transition is immutable or outside its PostgreSQL clock boundary',
        CONSTRAINT='d6_hold_booking_transition';
END;
$$;

CREATE OR REPLACE FUNCTION migo_booking.guard_hold_allocation() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='UPDATE' AND OLD.state='held' AND NEW.state IN ('released','confirmed')
       AND (NEW.tenant_id,NEW.id,NEW.venue_id,NEW.resource_id,NEW.kind,NEW.during,NEW.booking_id,NEW.snapshot_id,NEW.requirement_id)
           IS NOT DISTINCT FROM
           (OLD.tenant_id,OLD.id,OLD.venue_id,OLD.resource_id,OLD.kind,OLD.during,OLD.booking_id,OLD.snapshot_id,OLD.requirement_id)
       THEN
        RETURN NEW;
    END IF;
    RAISE check_violation USING MESSAGE='D6 allocation history is immutable outside its one-way transition',
        CONSTRAINT='d6_hold_allocation_transition';
END;
$$;
REVOKE ALL ON FUNCTION migo_booking.guard_hold_booking(),migo_booking.guard_hold_allocation() FROM PUBLIC;
