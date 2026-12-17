-- Синтетическая роль D4: только на этой репетиции, отдельно от миграции и D2 reader/writer.
GRANT USAGE ON SCHEMA migo_catalog,migo_session_store,migo_c1_read,migo_d2_scope,migo_c2_gate,migo_d4_confirm,migo_booking
    TO migo_d4_writer;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text),migo_c2_gate.lock_current_tenant()
    TO migo_d4_writer;

CREATE POLICY d4_actor ON migo_session_store.membership_admission FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d4_actor ON migo_session_store.verified_session FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d4_actor ON migo_d2_scope.venue_admission FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d4_actor ON migo_c1_read.tenant_state FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d4_actor ON migo_c1_read.venue_grant FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));

GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d4_writer;
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d4_writer;
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d2_scope.venue_admission TO migo_d4_writer;
GRANT SELECT (tenant_id,enabled,revision) ON migo_c1_read.tenant_state TO migo_d4_writer;
GRANT SELECT (tenant_id,account_id,venue_id,active,revision) ON migo_c1_read.venue_grant TO migo_d4_writer;

CREATE POLICY d4_actor ON migo_d4_confirm.venue_permission FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d4_receipt_scope ON migo_d4_confirm.receipt TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));

GRANT SELECT (tenant_id,principal_id,admission_id,venue_id,permission_id,revoked_at)
    ON migo_d4_confirm.venue_permission TO migo_d4_writer;
GRANT SELECT (tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id,xmin),
      INSERT (tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
    ON migo_d4_confirm.receipt TO migo_d4_writer;

CREATE POLICY d4_create ON migo_booking.booking FOR INSERT TO migo_d4_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND migo_session_store.scope_uuid('migo.d4_venue_id') IS NOT NULL);
CREATE POLICY d4_observe ON migo_booking.booking FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND EXISTS (
          SELECT FROM migo_booking.booking_snapshot s
          WHERE (s.tenant_id,s.booking_id,s.id)=(booking.tenant_id,booking.id,booking.current_snapshot_id)
            AND s.venue_id=migo_session_store.scope_uuid('migo.d4_venue_id')));
CREATE POLICY d4_snapshot ON migo_booking.booking_snapshot TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d4_req ON migo_booking.snapshot_requirement TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d4_allocation ON migo_booking.allocation TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));

-- xmin допустим лишь для сравнения XID в изолированной пробе.
GRANT INSERT (tenant_id,id,current_snapshot_id,state), SELECT (tenant_id,id,current_snapshot_id,xmin)
    ON migo_booking.booking TO migo_d4_writer;
GRANT INSERT (tenant_id,booking_id,id,version,venue_id,game,coach_required), SELECT (tenant_id,booking_id,id,venue_id,xmin)
    ON migo_booking.booking_snapshot TO migo_d4_writer;
GRANT INSERT (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds),
      SELECT (tenant_id,booking_id,snapshot_id,venue_id,during,xmin)
    ON migo_booking.snapshot_requirement TO migo_d4_writer;
GRANT INSERT (tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id),
      SELECT (tenant_id,booking_id,snapshot_id,venue_id,xmin)
    ON migo_booking.allocation TO migo_d4_writer;

-- В A2 есть базовое D2 назначение, но не старый Move и ещё нет отдельного D4 Confirm.
SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000001';
INSERT INTO migo_d2_scope.venue_admission VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006',
    '70000000-0000-0000-0000-000000000006','20000000-0000-0000-0000-000000000002');
