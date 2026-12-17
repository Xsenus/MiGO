CREATE SCHEMA migo_d6b4b_exec;
REVOKE ALL ON SCHEMA migo_d6b4b_exec FROM PUBLIC;
-- Временный свидетель внутри write XID. Открытый session id не записывается; после COMMIT/rollback строка отсутствует.
CREATE TABLE migo_d6b4b_exec.pending_scope (
    attempt_xid xid8 NOT NULL,
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    principal_id uuid NOT NULL,
    policy_revision bigint NOT NULL CHECK (policy_revision>0),
    session_mark bytea NOT NULL CHECK (octet_length(session_mark)=32),
    PRIMARY KEY(attempt_xid,tenant_id,booking_id)
);
ALTER TABLE migo_d6b4b_exec.pending_scope ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d6b4b_exec.pending_scope FORCE ROW LEVEL SECURITY;
REVOKE ALL ON TABLE migo_d6b4b_exec.pending_scope FROM PUBLIC;
GRANT SELECT (attempt_xid,tenant_id,venue_id,booking_id,snapshot_id,principal_id,policy_revision,session_mark),
      INSERT (attempt_xid,tenant_id,venue_id,booking_id,snapshot_id,principal_id,policy_revision,session_mark),
      DELETE ON migo_d6b4b_exec.pending_scope TO migo_d6b4b_write_guard;
CREATE POLICY d6b4b_same_attempt ON migo_d6b4b_exec.pending_scope TO migo_d6b4b_write_guard
    USING ((attempt_xid,tenant_id,venue_id,booking_id,snapshot_id,principal_id)=
      (pg_catalog.pg_current_xact_id_if_assigned(),migo_catalog.tenant_scope(),
       migo_session_store.scope_uuid('migo.d6b4b_venue_id'),migo_session_store.scope_uuid('migo.d6b4b_booking_id'),
       migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'),migo_session_store.scope_uuid('migo.session_subject_id')))
    WITH CHECK ((attempt_xid,tenant_id,venue_id,booking_id,snapshot_id,principal_id)=
      (pg_catalog.pg_current_xact_id_if_assigned(),migo_catalog.tenant_scope(),
       migo_session_store.scope_uuid('migo.d6b4b_venue_id'),migo_session_store.scope_uuid('migo.d6b4b_booking_id'),
       migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'),migo_session_store.scope_uuid('migo.session_subject_id')));

GRANT USAGE ON SCHEMA migo_d6b4b_exec TO migo_d6b4b_a,migo_d6b4b_b,migo_d6b4b_write_guard;
GRANT USAGE ON SCHEMA migo_d6b4b_gate,migo_booking,migo_catalog,migo_session_store,
    migo_c1_read,migo_d2_scope,migo_d4_confirm,migo_d5_availability TO migo_d6b4b_write_guard;
GRANT EXECUTE ON FUNCTION migo_d6b4b_gate.allowed_org(uuid),migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text)
    TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,venue_id,account_id,admission_id) ON migo_d2_scope.venue_admission TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,enabled) ON migo_c1_read.tenant_state TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,account_id,venue_id,active) ON migo_c1_read.venue_grant TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,venue_id,principal_id,admission_id,revoked_at)
    ON migo_d4_confirm.venue_permission TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id,
              promoted_at,xmin), UPDATE (state) ON migo_booking.booking TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,booking_id,id,venue_id,coach_required)
    ON migo_booking.booking_snapshot TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,venue_id,booking_id,snapshot_id,kind,resource_id,state,during,xmin), UPDATE (state)
    ON migo_booking.allocation TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,id,timezone_name) ON migo_catalog.venue TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,venue_id,revision,zone_name,horizon,valid_from,valid_until)
    ON migo_d5_availability.edition TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,venue_id,revision) ON migo_d5_availability.publication TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,open_count,break_count,closed_count)
    ON migo_d5_availability.resource_scope TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,kind,ordinal,span)
    ON migo_d5_availability.effective_window TO migo_d6b4b_write_guard;
GRANT SELECT (tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id,enrolled_policy_revision,xmin),
    INSERT (tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id,enrolled_policy_revision)
    ON migo_d4_confirm.receipt TO migo_d6b4b_write_guard;

CREATE POLICY d6b4b_exec ON migo_session_store.verified_session FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b4b_exec ON migo_session_store.membership_admission FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b4b_exec ON migo_d2_scope.venue_admission FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_c1_read.tenant_state FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d6b4b_exec ON migo_c1_read.venue_grant FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_d4_confirm.venue_permission FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));

CREATE POLICY d6b4b_exec ON migo_booking.booking FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d6b4b_booking_id')
           AND holder_account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND holder_venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec_update ON migo_booking.booking FOR UPDATE TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d6b4b_booking_id')
           AND current_snapshot_id=migo_session_store.scope_uuid('migo.d6b4b_snapshot_id') AND state='held'
           AND holder_account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND holder_venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d6b4b_booking_id')
           AND current_snapshot_id=migo_session_store.scope_uuid('migo.d6b4b_snapshot_id') AND state='confirmed'
           AND holder_account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND holder_venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_booking.booking_snapshot FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND booking_id=migo_session_store.scope_uuid('migo.d6b4b_booking_id')
           AND id=migo_session_store.scope_uuid('migo.d6b4b_snapshot_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_booking.allocation FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d6b4b_exec_update ON migo_booking.allocation FOR UPDATE TO migo_d6b4b_write_guard
    USING ((tenant_id,booking_id,snapshot_id,venue_id)=(migo_catalog.tenant_scope(),
           migo_session_store.scope_uuid('migo.d6b4b_booking_id'),migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'),
           migo_session_store.scope_uuid('migo.d6b4b_venue_id')) AND state='held')
    WITH CHECK ((tenant_id,booking_id,snapshot_id,venue_id)=(migo_catalog.tenant_scope(),
           migo_session_store.scope_uuid('migo.d6b4b_booking_id'),migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'),
           migo_session_store.scope_uuid('migo.d6b4b_venue_id')) AND state='confirmed');

CREATE POLICY d6b4b_exec ON migo_catalog.venue FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_d5_availability.edition FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_d5_availability.publication FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_d5_availability.resource_scope FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec ON migo_d5_availability.effective_window FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b4b_venue_id'));
CREATE POLICY d6b4b_exec_read ON migo_d4_confirm.receipt FOR SELECT TO migo_d6b4b_write_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND operation='promote_enrolled_hold');
CREATE POLICY d6b4b_exec_write ON migo_d4_confirm.receipt FOR INSERT TO migo_d6b4b_write_guard
    WITH CHECK ((tenant_id,principal_id,venue_id,booking_id,snapshot_id)=(migo_catalog.tenant_scope(),
            migo_session_store.scope_uuid('migo.session_subject_id'),migo_session_store.scope_uuid('migo.d6b4b_venue_id'),
            migo_session_store.scope_uuid('migo.d6b4b_booking_id'),migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'))
        AND operation='promote_enrolled_hold');
CREATE POLICY d6b4b_ordinary_receipt_only ON migo_d4_confirm.receipt AS RESTRICTIVE TO migo_d4_writer
    USING (operation='confirm_booking') WITH CHECK (operation='confirm_booking');
