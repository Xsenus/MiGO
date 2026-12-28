-- Одноразовое присоединение D1 к C1–C7; вне проб не запускается.
CREATE SCHEMA migo_d2_scope;
CREATE SCHEMA migo_d2_control;
REVOKE ALL ON SCHEMA migo_d2_scope,migo_d2_control FROM PUBLIC;

-- Старое назначение площадки не становится допуском новой инкарнации автоматически.
CREATE TABLE migo_d2_scope.venue_admission (
    tenant_id uuid NOT NULL,
    account_id uuid NOT NULL,
    admission_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    PRIMARY KEY (tenant_id,account_id,admission_id,venue_id),
    FOREIGN KEY (tenant_id,account_id,admission_id)
        REFERENCES migo_session_store.membership_admission(tenant_id,account_id,admission_id) ON DELETE RESTRICT,
    FOREIGN KEY (tenant_id,account_id,venue_id)
        REFERENCES migo_c1_read.venue_grant(tenant_id,account_id,venue_id) ON DELETE RESTRICT
);
ALTER TABLE migo_d2_scope.venue_admission ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d2_scope.venue_admission FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_tenant ON migo_d2_scope.venue_admission TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d2_subject ON migo_d2_scope.venue_admission FOR SELECT TO migo_d2_reader,migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d2_subject ON migo_session_store.verified_session FOR SELECT TO migo_d2_reader,migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d2_subject ON migo_session_store.membership_admission FOR SELECT TO migo_d2_reader,migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));

GRANT USAGE ON SCHEMA migo_d2_scope,migo_session_store,migo_catalog,migo_c1_read TO migo_d2_reader,migo_d2_writer;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_d2_reader,migo_d2_writer;
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d2_scope.venue_admission TO migo_d2_reader,migo_d2_writer;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d2_reader,migo_d2_writer;
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d2_reader,migo_d2_writer;

CREATE POLICY d2_tenant ON migo_c1_read.tenant_state FOR SELECT TO migo_d2_reader,migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d2_tenant ON migo_c1_read.venue_grant FOR SELECT TO migo_d2_reader,migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d2_tenant ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_d2_reader,migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d2_tenant_read ON migo_c1_read.booking FOR SELECT TO migo_d2_reader,migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d2_tenant_write ON migo_c1_read.booking FOR UPDATE TO migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());

-- Для актуального окна сначала отсекаем завершённую историю конкретной площадки.
-- Оставляем обе границы в ключе, включая брони, начавшиеся до окна.
CREATE INDEX d2_booking_calendar_window
    ON migo_c1_read.booking (tenant_id, venue_id, ends_at, starts_at);

GRANT SELECT (tenant_id,enabled,revision) ON migo_c1_read.tenant_state TO migo_d2_reader,migo_d2_writer;
GRANT SELECT (tenant_id,account_id,venue_id,active,move_allowed,revision)
    ON migo_c1_read.venue_grant TO migo_d2_reader,migo_d2_writer;
GRANT SELECT (tenant_id,venue_id,data_revision) ON migo_c1_read.venue_calendar_projection TO migo_d2_reader,migo_d2_writer;
GRANT SELECT (tenant_id,venue_id,id,client_id,starts_at,ends_at,state) ON migo_c1_read.booking TO migo_d2_reader;
GRANT SELECT (tenant_id,venue_id,id,item_id,revision,xmin), UPDATE (item_id) ON migo_c1_read.booking TO migo_d2_writer;

GRANT USAGE ON SCHEMA migo_c2_gate,migo_c3_receipt,migo_c7_effect TO migo_d2_writer;
GRANT EXECUTE ON FUNCTION migo_c2_gate.lock_current_tenant(),migo_c3_receipt.scope_uuid(text) TO migo_d2_writer;
CREATE POLICY d2_receipt ON migo_c3_receipt.move_receipt TO migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_c3_receipt.scope_uuid('migo.c3_principal_id')
           AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_c3_receipt.scope_uuid('migo.c3_principal_id')
                AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'));
GRANT SELECT (tenant_id,principal_id,operation,command_key,venue_id,fingerprint,booking_id,item_id,resulting_revision,xmin),
      INSERT (tenant_id,principal_id,operation,command_key,venue_id,fingerprint,booking_id,item_id,resulting_revision)
      ON migo_c3_receipt.move_receipt TO migo_d2_writer;
CREATE POLICY d2_effect ON migo_c7_effect.audit_transition TO migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'));
CREATE POLICY d2_effect ON migo_c7_effect.outbox_event TO migo_d2_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_c3_receipt.scope_uuid('migo.c3_venue_id'));
-- xmin нужен только для проверки четырёх записей на одном XID, не даёт SELECT прочих колонок.
GRANT SELECT (tenant_id,venue_id,booking_id,booking_revision,event_kind,event_version,xmin),
      INSERT (tenant_id,venue_id,booking_id,booking_revision)
      ON migo_c7_effect.audit_transition,migo_c7_effect.outbox_event TO migo_d2_writer;

-- Definer не владеет БД/схемой/таблицами, не логинится и имеет только указанные столбцы.
GRANT USAGE ON SCHEMA migo_session_store,migo_catalog,migo_c2_gate TO migo_d2_revoke_guard;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_c2_gate.lock_current_tenant() TO migo_d2_revoke_guard;
CREATE POLICY d2_revoke_a ON migo_session_store.membership_admission TO migo_d2_revoke_guard
    USING (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_catalog.tenant_scope())
    WITH CHECK (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d2_revoke_a ON migo_session_store.verified_session TO migo_d2_revoke_guard
    USING (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_catalog.tenant_scope())
    WITH CHECK (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_catalog.tenant_scope());
GRANT SELECT (tenant_id,account_id,admission_id,revoked_at), UPDATE (revoked_at)
    ON migo_session_store.membership_admission TO migo_d2_revoke_guard;
GRANT SELECT (tenant_id,account_id,session_id,revoked_at), UPDATE (revoked_at)
    ON migo_session_store.verified_session TO migo_d2_revoke_guard;

CREATE FUNCTION migo_d2_control.revoke_current(target_kind text, subject uuid, target_id uuid) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    t uuid := migo_catalog.tenant_scope();
BEGIN
    -- Не доверяем предоставленному GUC. До lock и DML проверяются исходный LOGIN и закрытый клуб.
    IF SESSION_USER <> 'migo_d2_revoker_a'
       OR t IS DISTINCT FROM '10000000-0000-0000-0000-000000000001'::uuid
       OR subject IS NULL OR target_id IS NULL OR target_kind IS NULL
       OR target_kind NOT IN ('session','admission') THEN RETURN false;
    END IF;
    IF NOT migo_c2_gate.lock_current_tenant() THEN RETURN false; END IF;
    IF target_kind='session' THEN
        UPDATE migo_session_store.verified_session s SET revoked_at=pg_catalog.clock_timestamp()
            WHERE s.tenant_id=t AND s.account_id=subject AND s.session_id=target_id AND s.revoked_at IS NULL;
    ELSE
        UPDATE migo_session_store.membership_admission a SET revoked_at=pg_catalog.clock_timestamp()
            WHERE a.tenant_id=t AND a.account_id=subject AND a.admission_id=target_id AND a.revoked_at IS NULL;
    END IF;
    RETURN FOUND;
END;
$$;
REVOKE ALL ON FUNCTION migo_d2_control.revoke_current(text,uuid,uuid) FROM PUBLIC;

-- Синтетические факты поверх исходных двух клубов; session B отдельный глобальный handle.
SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000001';
INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id,admitted_at)
VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','70000000-0000-0000-0000-000000000006',
        statement_timestamp()-interval '2 hours');
INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','70000000-0000-0000-0000-000000000006',
        '50000000-0000-0000-0000-000000000006',statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
INSERT INTO migo_d2_scope.venue_admission VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006',
        '70000000-0000-0000-0000-000000000006','20000000-0000-0000-0000-000000000001');

SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000002';
INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id,admitted_at)
VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','70000000-0000-0000-0000-000000000006',
        statement_timestamp()-interval '2 hours');
INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','70000000-0000-0000-0000-000000000006',
        '50000000-0000-0000-0000-000000000016',statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
INSERT INTO migo_d2_scope.venue_admission VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006',
        '70000000-0000-0000-0000-000000000006','20000000-0000-0000-0000-000000000001');
