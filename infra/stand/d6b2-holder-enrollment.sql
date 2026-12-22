-- Только fixture на приватном Stand. Доверенные service-login выбираются по tenant, не для прямого SQL клиента.
CREATE SCHEMA migo_d6b2_fixture;
REVOKE ALL ON SCHEMA migo_d6b2_fixture FROM PUBLIC;

CREATE FUNCTION migo_d6b2_fixture.allowed_org(t uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT t=CASE SESSION_USER
      WHEN 'migo_d6b2_holder_a' THEN '10000000-0000-0000-0000-000000000001'::uuid
      WHEN 'migo_d6b2_holder_b' THEN '10000000-0000-0000-0000-000000000002'::uuid
      ELSE NULL::uuid END;
$$;
REVOKE ALL ON FUNCTION migo_d6b2_fixture.allowed_org(uuid) FROM PUBLIC;

CREATE TABLE migo_d6b2_fixture.permit (
    tenant_id uuid NOT NULL,
    account_id uuid NOT NULL,
    admission_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    PRIMARY KEY (tenant_id,account_id,admission_id,venue_id),
    FOREIGN KEY (tenant_id,account_id,admission_id,venue_id)
        REFERENCES migo_d2_scope.venue_admission(tenant_id,account_id,admission_id,venue_id) ON DELETE RESTRICT
);
ALTER TABLE migo_d6b2_fixture.permit ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d6b2_fixture.permit FORCE ROW LEVEL SECURITY;
REVOKE ALL ON TABLE migo_d6b2_fixture.permit FROM PUBLIC;
CREATE POLICY d6b2_owner ON migo_d6b2_fixture.permit TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d6b2_subject ON migo_d6b2_fixture.permit FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b2_venue_id'));

GRANT USAGE ON SCHEMA migo_d6b2_fixture,migo_catalog,migo_booking,migo_session_store,migo_d2_scope,migo_c1_read,migo_c2_gate
    TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT EXECUTE ON FUNCTION migo_d6b2_fixture.allowed_org(uuid),migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text),
    migo_c2_gate.lock_current_tenant() TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d6b2_fixture.permit,migo_d2_scope.venue_admission
    TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT SELECT (tenant_id,enabled,revision) ON migo_c1_read.tenant_state TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT SELECT (tenant_id,account_id,venue_id,active,move_allowed,revision)
    ON migo_c1_read.venue_grant TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT SELECT (tenant_id,venue_id,data_revision) ON migo_c1_read.venue_calendar_projection TO migo_d6b2_holder_a,migo_d6b2_holder_b;

CREATE POLICY d6b2_subject ON migo_session_store.membership_admission FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b2_subject ON migo_session_store.verified_session FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b2_subject ON migo_d2_scope.venue_admission FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b2_tenant ON migo_c1_read.tenant_state FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id));
CREATE POLICY d6b2_subject ON migo_c1_read.venue_grant FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b2_tenant ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id));

GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id),
      INSERT (tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id)
    ON migo_booking.booking TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT INSERT (tenant_id,booking_id,id,version,venue_id,game,coach_required)
    ON migo_booking.booking_snapshot TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT INSERT (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds),
      SELECT (during) ON migo_booking.snapshot_requirement TO migo_d6b2_holder_a,migo_d6b2_holder_b;
GRANT INSERT (tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
    ON migo_booking.allocation TO migo_d6b2_holder_a,migo_d6b2_holder_b;

CREATE POLICY d6b2_insert ON migo_booking.booking FOR INSERT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    WITH CHECK (state='held' AND tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
      AND holder_account_id=migo_session_store.scope_uuid('migo.session_subject_id')
      AND holder_admission_id=migo_session_store.scope_uuid('migo.d6b2_admission_id')
      AND holder_venue_id=migo_session_store.scope_uuid('migo.d6b2_venue_id')
      AND EXISTS (SELECT FROM migo_d6b2_fixture.permit p
          WHERE (p.tenant_id,p.account_id,p.admission_id,p.venue_id)=
                (booking.tenant_id,booking.holder_account_id,booking.holder_admission_id,booking.holder_venue_id))
      -- Дополнительный DB барьер для raw INSERT после отзыва. GUC этого service role не заменяет D1 session.
      AND EXISTS (SELECT FROM migo_session_store.membership_admission m
          WHERE (m.tenant_id,m.account_id,m.admission_id)=
                (booking.tenant_id,booking.holder_account_id,booking.holder_admission_id)
            AND m.revoked_at IS NULL AND m.admitted_at<=pg_catalog.clock_timestamp()));
CREATE POLICY d6b2_read ON migo_booking.booking FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
      AND holder_account_id=migo_session_store.scope_uuid('migo.session_subject_id')
      AND holder_admission_id=migo_session_store.scope_uuid('migo.d6b2_admission_id')
      AND holder_venue_id=migo_session_store.scope_uuid('migo.d6b2_venue_id'));
CREATE POLICY d6b2_insert ON migo_booking.booking_snapshot FOR INSERT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
      AND venue_id=migo_session_store.scope_uuid('migo.d6b2_venue_id'));
CREATE POLICY d6b2_insert ON migo_booking.snapshot_requirement FOR INSERT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
      AND venue_id=migo_session_store.scope_uuid('migo.d6b2_venue_id'));
CREATE POLICY d6b2_read ON migo_booking.snapshot_requirement FOR SELECT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
      AND venue_id=migo_session_store.scope_uuid('migo.d6b2_venue_id'));
CREATE POLICY d6b2_insert ON migo_booking.allocation FOR INSERT TO migo_d6b2_holder_a,migo_d6b2_holder_b
    WITH CHECK (state='held' AND tenant_id=migo_catalog.tenant_scope() AND migo_d6b2_fixture.allowed_org(tenant_id)
      AND venue_id=migo_session_store.scope_uuid('migo.d6b2_venue_id'));
