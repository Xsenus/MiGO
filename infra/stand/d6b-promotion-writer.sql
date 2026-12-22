-- Не входит в D6B Up. Это доверенные временные акторы ровно одной синтетической площадки, не user sessions.
CREATE SCHEMA migo_d6b_fixture;
REVOKE ALL ON SCHEMA migo_d6b_fixture FROM PUBLIC;
CREATE FUNCTION migo_d6b_fixture.allowed_venue(t uuid,v uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT v='20000000-0000-0000-0000-000000000001'::uuid AND t=CASE SESSION_USER
      WHEN 'migo_d6b_promote_a1' THEN '10000000-0000-0000-0000-000000000001'::uuid
      WHEN 'migo_d6b_promote_b1' THEN '10000000-0000-0000-0000-000000000002'::uuid
      ELSE NULL::uuid END;
$$;
REVOKE ALL ON FUNCTION migo_d6b_fixture.allowed_venue(uuid,uuid) FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_d6b_fixture,migo_booking,migo_catalog,migo_d4_confirm TO migo_d6b_promote_a1,migo_d6b_promote_b1;
GRANT EXECUTE ON FUNCTION migo_d6b_fixture.allowed_venue(uuid,uuid),migo_catalog.tenant_scope()
    TO migo_d6b_promote_a1,migo_d6b_promote_b1;

GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at),
      UPDATE (state) ON migo_booking.booking TO migo_d6b_promote_a1,migo_d6b_promote_b1;
GRANT SELECT (tenant_id,booking_id,id,version,venue_id,game,coach_required)
    ON migo_booking.booking_snapshot TO migo_d6b_promote_a1,migo_d6b_promote_b1;
GRANT SELECT (tenant_id,id,venue_id,kind,resource_id,during,state,booking_id,snapshot_id,requirement_id),
      UPDATE (state) ON migo_booking.allocation TO migo_d6b_promote_a1,migo_d6b_promote_b1;
GRANT SELECT (tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id),
      INSERT (tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
    ON migo_d4_confirm.receipt TO migo_d6b_promote_a1,migo_d6b_promote_b1;

CREATE POLICY fixture_d6b_read_snapshot ON migo_booking.booking_snapshot FOR SELECT TO migo_d6b_promote_a1,migo_d6b_promote_b1
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b_fixture.allowed_venue(tenant_id,venue_id));
CREATE POLICY fixture_d6b_booking_read ON migo_booking.booking FOR SELECT TO migo_d6b_promote_a1,migo_d6b_promote_b1
    USING (tenant_id=migo_catalog.tenant_scope() AND EXISTS (SELECT FROM migo_booking.booking_snapshot s
        WHERE (s.tenant_id,s.booking_id,s.id)=(booking.tenant_id,booking.id,booking.current_snapshot_id)));
CREATE POLICY fixture_d6b_booking_update ON migo_booking.booking FOR UPDATE TO migo_d6b_promote_a1,migo_d6b_promote_b1
    USING (tenant_id=migo_catalog.tenant_scope() AND state='held' AND EXISTS (SELECT FROM migo_booking.booking_snapshot s
        WHERE (s.tenant_id,s.booking_id,s.id)=(booking.tenant_id,booking.id,booking.current_snapshot_id)))
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND state='confirmed' AND EXISTS (SELECT FROM migo_booking.booking_snapshot s
        WHERE (s.tenant_id,s.booking_id,s.id)=(booking.tenant_id,booking.id,booking.current_snapshot_id)));
CREATE POLICY fixture_d6b_allocation_read ON migo_booking.allocation FOR SELECT TO migo_d6b_promote_a1,migo_d6b_promote_b1
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b_fixture.allowed_venue(tenant_id,venue_id));
CREATE POLICY fixture_d6b_allocation_update ON migo_booking.allocation FOR UPDATE TO migo_d6b_promote_a1,migo_d6b_promote_b1
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b_fixture.allowed_venue(tenant_id,venue_id) AND state='held')
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND migo_d6b_fixture.allowed_venue(tenant_id,venue_id) AND state='confirmed');
CREATE POLICY fixture_d6b_receipt ON migo_d4_confirm.receipt TO migo_d6b_promote_a1,migo_d6b_promote_b1
    USING (tenant_id=migo_catalog.tenant_scope() AND migo_d6b_fixture.allowed_venue(tenant_id,venue_id)
           AND principal_id='80000000-0000-0000-0000-000000000001'::uuid)
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND migo_d6b_fixture.allowed_venue(tenant_id,venue_id)
           AND principal_id='80000000-0000-0000-0000-000000000001'::uuid);
