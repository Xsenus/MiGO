-- Только одноразовые доверенные писатели D6A. Не назначать LOGIN операторам/арендаторам.
CREATE SCHEMA migo_d6_fixture;
REVOKE ALL ON SCHEMA migo_d6_fixture FROM PUBLIC;
CREATE FUNCTION migo_d6_fixture.allowed_tenant() RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE SESSION_USER
      WHEN 'migo_d6_hold_a' THEN '10000000-0000-0000-0000-000000000001'::uuid
      WHEN 'migo_d6_hold_b' THEN '10000000-0000-0000-0000-000000000002'::uuid
      ELSE NULL::uuid END;
$$;
REVOKE ALL ON FUNCTION migo_d6_fixture.allowed_tenant() FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_d6_fixture,migo_booking,migo_catalog TO migo_d6_hold_a,migo_d6_hold_b;
GRANT EXECUTE ON FUNCTION migo_d6_fixture.allowed_tenant(),migo_catalog.tenant_scope() TO migo_d6_hold_a,migo_d6_hold_b;

GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at),
      INSERT (tenant_id,id,current_snapshot_id,state,expires_at), UPDATE (state)
    ON migo_booking.booking TO migo_d6_hold_a,migo_d6_hold_b;
GRANT INSERT (tenant_id,booking_id,id,version,venue_id,game,coach_required)
    ON migo_booking.booking_snapshot TO migo_d6_hold_a,migo_d6_hold_b;
GRANT INSERT (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds),
      SELECT (during)
    ON migo_booking.snapshot_requirement TO migo_d6_hold_a,migo_d6_hold_b;
GRANT INSERT (tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id),
      SELECT (tenant_id,resource_id,during,state,booking_id,snapshot_id), UPDATE (state)
    ON migo_booking.allocation TO migo_d6_hold_a,migo_d6_hold_b;

CREATE POLICY fixture_d6_scope ON migo_booking.booking TO migo_d6_hold_a,migo_d6_hold_b
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6_fixture.allowed_tenant())
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6_fixture.allowed_tenant()
                AND state IN ('held','expired'));
CREATE POLICY fixture_d6_scope ON migo_booking.allocation TO migo_d6_hold_a,migo_d6_hold_b
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6_fixture.allowed_tenant())
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6_fixture.allowed_tenant()
                AND state IN ('held','released'));
CREATE POLICY fixture_d6_insert ON migo_booking.booking_snapshot FOR INSERT TO migo_d6_hold_a,migo_d6_hold_b
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6_fixture.allowed_tenant());
CREATE POLICY fixture_d6_insert ON migo_booking.snapshot_requirement FOR INSERT TO migo_d6_hold_a,migo_d6_hold_b
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6_fixture.allowed_tenant());
CREATE POLICY fixture_d6_returning ON migo_booking.snapshot_requirement FOR SELECT TO migo_d6_hold_a,migo_d6_hold_b
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6_fixture.allowed_tenant());
