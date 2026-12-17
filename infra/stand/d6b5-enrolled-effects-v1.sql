-- Version 1, закрытый opt-in DDL только для собственного одноразового Stand. Никаких LOGIN/GRANT/автозапуска.
-- Глобальная проверка существующих записей не должна ложно пройти из-за FORCE RLS у migo_owner.
SET LOCAL search_path=pg_catalog,pg_temp;
DO $$
BEGIN
    IF SESSION_USER<>'migo_bootstrap' OR CURRENT_USER<>SESSION_USER OR pg_catalog.current_database()<>'migo_stand'
       OR pg_catalog.inet_server_addr() IS NOT NULL OR pg_catalog.inet_client_addr() IS NOT NULL
       OR pg_catalog.current_setting('listen_addresses')<>'' OR
          coalesce(pg_catalog.current_setting('migo.stand_run',true),'') NOT LIKE 'migo-stand-%' THEN
        RAISE insufficient_privilege USING MESSAGE='D6B5 requires own sealed disposable stand';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_catalog.pg_constraint c
            WHERE c.conrelid='migo_booking.booking'::regclass AND c.confrelid='migo_d4_confirm.receipt'::regclass
              AND c.conname='d6b4b_enrolled_receipt' AND c.contype='f' AND c.convalidated AND c.condeferrable AND c.condeferred
              AND pg_catalog.pg_get_constraintdef(c.oid,false)=
                   'FOREIGN KEY (tenant_id, enrolled_promotion_booking_id, holder_account_id, enrolled_promotion_operation) REFERENCES migo_d4_confirm.receipt(tenant_id, booking_id, principal_id, operation) DEFERRABLE INITIALLY DEFERRED')
       OR NOT EXISTS (SELECT FROM pg_catalog.pg_attribute a
              JOIN pg_catalog.pg_attrdef d ON (d.adrelid,d.adnum)=(a.attrelid,a.attnum)
              WHERE a.attrelid='migo_booking.booking'::regclass AND a.attname='enrolled_promotion_operation'
                AND a.attgenerated='s' AND pg_catalog.pg_get_expr(d.adbin,d.adrelid)=$kind$'promote_enrolled_hold'::text$kind$)
       OR NOT EXISTS (SELECT FROM pg_catalog.pg_attribute a
              JOIN pg_catalog.pg_attrdef d ON (d.adrelid,d.adnum)=(a.attrelid,a.attnum)
              WHERE a.attrelid='migo_booking.booking'::regclass AND a.attname='enrolled_promotion_booking_id'
                AND a.attgenerated='s' AND pg_catalog.regexp_replace(pg_catalog.pg_get_expr(d.adbin,d.adrelid),'[[:space:]]','','g')=
                 'CASEWHEN((promoted_atISNOTNULL)AND(holder_account_idISNOTNULL))THENidELSENULL::uuidEND')
       OR NOT EXISTS (SELECT FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_proc p ON p.oid=t.tgfoid
              WHERE t.tgrelid='migo_booking.booking'::regclass AND t.tgname='d6b4b_precommit'
                AND t.tgtype=17 AND NOT t.tgisinternal AND t.tgconstraint<>0
                AND t.tgdeferrable AND t.tginitdeferred AND t.tgenabled='O'
                AND t.tgfoid=pg_catalog.to_regprocedure('migo_d6b4b_exec.commit_guard()')
                AND p.prosecdef AND p.proowner=pg_catalog.to_regrole('migo_d6b4b_write_guard')
                AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                AND pg_catalog.pg_get_triggerdef(t.oid,false)=
                 $definition$CREATE CONSTRAINT TRIGGER d6b4b_precommit AFTER UPDATE ON migo_booking.booking DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (((old.state = 'held'::text) AND (new.state = 'confirmed'::text) AND (new.holder_account_id IS NOT NULL))) EXECUTE FUNCTION migo_d6b4b_exec.commit_guard()$definition$) THEN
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
