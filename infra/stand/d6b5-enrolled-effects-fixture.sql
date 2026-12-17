-- Права и recorder только тестовой БД; обычные D4 и D6B4A не получают ни USAGE, ни table прав.
GRANT USAGE ON SCHEMA migo_d6b5_effect TO migo_d6b5_recorder,migo_d6b5_reader_a,migo_d6b5_reader_b,migo_d6b4b_write_guard;
GRANT USAGE ON SCHEMA migo_catalog,migo_session_store,migo_d6b4b_gate TO migo_d6b5_recorder;
GRANT USAGE ON SCHEMA migo_catalog,migo_session_store TO migo_d6b5_reader_a,migo_d6b5_reader_b;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text)
    TO migo_d6b5_recorder,migo_d6b5_reader_a,migo_d6b5_reader_b;
GRANT EXECUTE ON FUNCTION migo_d6b4b_gate.allowed_org(uuid) TO migo_d6b5_recorder;
GRANT SELECT (tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version,xmin),
    INSERT (tenant_id,venue_id,booking_id,snapshot_id)
    ON migo_d6b5_effect.audit_transition,migo_d6b5_effect.outbox_event TO migo_d6b5_recorder;
GRANT SELECT (tenant_id,venue_id,event_kind,event_version,recorded_at)
    ON migo_d6b5_effect.audit_transition,migo_d6b5_effect.outbox_event TO migo_d6b5_reader_a,migo_d6b5_reader_b;

CREATE FUNCTION migo_d6b5_effect.exact_target(t uuid,v uuid,b uuid,s uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT migo_d6b4b_gate.allowed_org(t) AND (t,v,b,s)=(migo_catalog.tenant_scope(),
        migo_session_store.scope_uuid('migo.d6b4b_venue_id'),migo_session_store.scope_uuid('migo.d6b4b_booking_id'),
        migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'));
$$;
REVOKE ALL ON FUNCTION migo_d6b5_effect.exact_target(uuid,uuid,uuid,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION migo_d6b5_effect.exact_target(uuid,uuid,uuid,uuid) TO migo_d6b5_recorder;

CREATE FUNCTION migo_d6b5_effect.reader_scope(t uuid,v uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT t=(CASE SESSION_USER
                WHEN 'migo_d6b5_reader_a' THEN '10000000-0000-0000-0000-000000000001'::uuid
                WHEN 'migo_d6b5_reader_b' THEN '10000000-0000-0000-0000-000000000002'::uuid ELSE NULL END)
       AND v='20000000-0000-0000-0000-000000000001'::uuid
       AND (t,v)=(migo_catalog.tenant_scope(),migo_session_store.scope_uuid('migo.d6b5_reader_venue_id'));
$$;
REVOKE ALL ON FUNCTION migo_d6b5_effect.reader_scope(uuid,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION migo_d6b5_effect.reader_scope(uuid,uuid) TO migo_d6b5_reader_a,migo_d6b5_reader_b;

CREATE POLICY d6b5_record_audit ON migo_d6b5_effect.audit_transition FOR INSERT TO migo_d6b5_recorder
    WITH CHECK (migo_d6b5_effect.exact_target(tenant_id,venue_id,booking_id,snapshot_id));
CREATE POLICY d6b5_record_outbox ON migo_d6b5_effect.outbox_event FOR INSERT TO migo_d6b5_recorder
    WITH CHECK (migo_d6b5_effect.exact_target(tenant_id,venue_id,booking_id,snapshot_id));
CREATE POLICY d6b5_witness_audit ON migo_d6b5_effect.audit_transition FOR SELECT TO migo_d6b5_recorder
    USING (migo_d6b5_effect.exact_target(tenant_id,venue_id,booking_id,snapshot_id));
CREATE POLICY d6b5_witness_outbox ON migo_d6b5_effect.outbox_event FOR SELECT TO migo_d6b5_recorder
    USING (migo_d6b5_effect.exact_target(tenant_id,venue_id,booking_id,snapshot_id));
CREATE POLICY d6b5_fixture_read ON migo_d6b5_effect.audit_transition FOR SELECT TO migo_d6b5_reader_a,migo_d6b5_reader_b
    USING (migo_d6b5_effect.reader_scope(tenant_id,venue_id));
CREATE POLICY d6b5_fixture_read ON migo_d6b5_effect.outbox_event FOR SELECT TO migo_d6b5_reader_a,migo_d6b5_reader_b
    USING (migo_d6b5_effect.reader_scope(tenant_id,venue_id));

-- Вызывается только AFTER INSERT нашей операции. D6B4B BEFORE INSERT уже проверил роль точного исполнителя.
CREATE FUNCTION migo_d6b5_effect.record_receipt() RETURNS trigger
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF NEW.operation<>'promote_enrolled_hold' OR NOT coalesce(migo_d6b5_effect.exact_target(
        NEW.tenant_id,NEW.venue_id,NEW.booking_id,NEW.snapshot_id),false) THEN
       RAISE insufficient_privilege USING MESSAGE='D6B5 exact enrolled effect unavailable';
    END IF;
    INSERT INTO migo_d6b5_effect.audit_transition (tenant_id,venue_id,booking_id,snapshot_id)
       VALUES (NEW.tenant_id,NEW.venue_id,NEW.booking_id,NEW.snapshot_id);
    INSERT INTO migo_d6b5_effect.outbox_event (tenant_id,venue_id,booking_id,snapshot_id)
       VALUES (NEW.tenant_id,NEW.venue_id,NEW.booking_id,NEW.snapshot_id);
    RETURN NULL;
END;
$$;
REVOKE ALL ON FUNCTION migo_d6b5_effect.record_receipt() FROM PUBLIC;
CREATE TRIGGER d6b5_receipt_effects AFTER INSERT ON migo_d4_confirm.receipt
    FOR EACH ROW WHEN (NEW.operation='promote_enrolled_hold') EXECUTE FUNCTION migo_d6b5_effect.record_receipt();

-- Только private D6B4B write guard вызывает this boolean. Эффекты обязаны появиться в уже наблюдаемом write XID.
CREATE FUNCTION migo_d6b5_effect.pending_same_xid() RETURNS boolean
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (SELECT
       FROM migo_d6b5_effect.audit_transition a JOIN migo_d6b5_effect.outbox_event o
       ON (a.tenant_id,a.venue_id,a.booking_id,a.snapshot_id,a.event_kind,a.event_version)=
          (o.tenant_id,o.venue_id,o.booking_id,o.snapshot_id,o.event_kind,o.event_version)
       WHERE migo_d6b5_effect.exact_target(a.tenant_id,a.venue_id,a.booking_id,a.snapshot_id)
          AND a.xmin=pg_catalog.pg_current_xact_id_if_assigned()::xid AND o.xmin=a.xmin);
$$;
REVOKE ALL ON FUNCTION migo_d6b5_effect.pending_same_xid() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION migo_d6b5_effect.pending_same_xid() TO migo_d6b4b_write_guard;
