-- Только одноразовый Stand. A/B — доверенные серверные LOGIN, guard не может войти или писать.
CREATE SCHEMA migo_d6b3_gate;
REVOKE ALL ON SCHEMA migo_d6b3_gate FROM PUBLIC;

CREATE FUNCTION migo_d6b3_gate.allowed_org(t uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT t=CASE SESSION_USER
      WHEN 'migo_d6b3_a' THEN '10000000-0000-0000-0000-000000000001'::uuid
      WHEN 'migo_d6b3_b' THEN '10000000-0000-0000-0000-000000000002'::uuid
      ELSE NULL::uuid END;
$$;
REVOKE ALL ON FUNCTION migo_d6b3_gate.allowed_org(uuid) FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_d6b3_gate,migo_catalog,migo_session_store
    TO migo_d6b3_a,migo_d6b3_b,migo_d6b3_guard;
GRANT USAGE ON SCHEMA migo_booking,migo_d2_scope,migo_c1_read,migo_d4_confirm TO migo_d6b3_guard;
GRANT USAGE ON SCHEMA migo_c2_gate TO migo_d6b3_a,migo_d6b3_b;
GRANT USAGE ON SCHEMA migo_d5_availability TO migo_d6b3_a,migo_d6b3_b,migo_d6b3_guard;
GRANT EXECUTE ON FUNCTION migo_d6b3_gate.allowed_org(uuid),migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text)
    TO migo_d6b3_a,migo_d6b3_b,migo_d6b3_guard;
GRANT EXECUTE ON FUNCTION migo_c2_gate.lock_current_tenant() TO migo_d6b3_a,migo_d6b3_b;

GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d6b3_guard;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d6b3_guard;
GRANT SELECT (tenant_id,venue_id,account_id,admission_id) ON migo_d2_scope.venue_admission TO migo_d6b3_guard;
GRANT SELECT (tenant_id,enabled) ON migo_c1_read.tenant_state TO migo_d6b3_guard;
GRANT SELECT (tenant_id,account_id,venue_id,active) ON migo_c1_read.venue_grant TO migo_d6b3_guard;
GRANT SELECT (tenant_id,venue_id,principal_id,admission_id,revoked_at)
    ON migo_d4_confirm.venue_permission TO migo_d6b3_guard;
GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id)
    ON migo_booking.booking TO migo_d6b3_guard;
GRANT SELECT (tenant_id,booking_id,id,venue_id,coach_required)
    ON migo_booking.booking_snapshot TO migo_d6b3_guard;
-- Только NOLOGIN guard видит внутренние ссылки, нужные для точного исключения. Actor не читает allocation.
GRANT SELECT (tenant_id,venue_id,booking_id,snapshot_id,kind,resource_id,state,during)
    ON migo_booking.allocation TO migo_d6b3_guard;

CREATE POLICY d6b3_guard ON migo_session_store.verified_session FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b3_guard ON migo_session_store.membership_admission FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6b3_guard ON migo_d2_scope.venue_admission FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_guard ON migo_c1_read.tenant_state FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d6b3_guard ON migo_c1_read.venue_grant FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_guard ON migo_d4_confirm.venue_permission FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_guard ON migo_booking.booking FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d6b3_booking_id')
           AND holder_account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND holder_venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_guard ON migo_booking.booking_snapshot FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND booking_id=migo_session_store.scope_uuid('migo.d6b3_booking_id')
           AND id=migo_session_store.scope_uuid('migo.d6b3_snapshot_id')
           AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_guard ON migo_booking.allocation FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope()); -- Тренер общий на tenant, venue тут не фильтруется.

CREATE FUNCTION migo_d6b3_gate.held_windows()
RETURNS TABLE(kind text, resource_id uuid, during tstzrange)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    WITH scope AS MATERIALIZED (
        SELECT migo_catalog.tenant_scope() t, migo_session_store.scope_uuid('migo.session_subject_id') subject,
            migo_session_store.scope_uuid('migo.d6b3_venue_id') v, migo_session_store.scope_uuid('migo.d6b3_booking_id') b,
            migo_session_store.scope_uuid('migo.d6b3_snapshot_id') snap,
            migo_session_store.scope_uuid('migo.d6b3_session_id') sess, pg_catalog.clock_timestamp() observed
    ), candidate AS MATERIALIZED (
        SELECT x.t,x.v,x.b,x.snap,s.coach_required
        FROM scope x
        JOIN migo_booking.booking h ON (h.tenant_id,h.id,h.current_snapshot_id,h.holder_venue_id,h.holder_account_id)
                                   =(x.t,x.b,x.snap,x.v,x.subject)
        JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id,s.venue_id)=(x.t,x.b,x.snap,x.v)
        JOIN migo_session_store.verified_session j ON (j.tenant_id,j.account_id,j.admission_id,j.session_id)
                                                  =(x.t,x.subject,h.holder_admission_id,x.sess)
        JOIN migo_session_store.membership_admission m ON (m.tenant_id,m.account_id,m.admission_id)
                                                       =(j.tenant_id,j.account_id,j.admission_id)
        JOIN migo_d2_scope.venue_admission a ON (a.tenant_id,a.account_id,a.admission_id,a.venue_id)
                                            =(x.t,x.subject,j.admission_id,x.v)
        JOIN migo_c1_read.tenant_state t ON t.tenant_id=x.t AND t.enabled
        JOIN migo_c1_read.venue_grant g ON (g.tenant_id,g.account_id,g.venue_id)=(x.t,x.subject,x.v) AND g.active
        JOIN migo_d4_confirm.venue_permission p ON (p.tenant_id,p.principal_id,p.admission_id,p.venue_id)
                                               =(x.t,x.subject,j.admission_id,x.v) AND p.revoked_at IS NULL
        WHERE migo_d6b3_gate.allowed_org(x.t) IS TRUE AND pg_catalog.current_setting('transaction_read_only')='on'
          AND EXISTS (SELECT FROM pg_catalog.pg_locks l
                WHERE l.pid=pg_catalog.pg_backend_pid() AND l.locktype='advisory' AND l.classid=184161052
                  AND l.objid::bigint=(pg_catalog.hashtext(x.t::text)::bigint & 4294967295)
                  AND l.objsubid=2 AND l.granted AND l.mode='ExclusiveLock')
          AND h.state='held' AND x.observed<h.expires_at AND j.revoked_at IS NULL AND m.revoked_at IS NULL
          AND m.admitted_at<=j.starts_at AND j.starts_at<=x.observed AND x.observed<j.expires_at
    ), owned AS MATERIALIZED (
        SELECT a.kind,a.resource_id,a.during,a.state,c.coach_required
        FROM candidate c JOIN migo_booking.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)
                                                       =(c.t,c.b,c.snap,c.v)
    ), complete AS (
        SELECT count(*)=CASE WHEN bool_or(coach_required) THEN 2 ELSE 1 END
           AND count(*) FILTER (WHERE kind='court')=1
           AND count(*) FILTER (WHERE kind='coach')=CASE WHEN bool_or(coach_required) THEN 1 ELSE 0 END
           AND count(DISTINCT resource_id)=count(*) AND bool_and(state='held') ok FROM owned
    )
    SELECT o.kind,o.resource_id,o.during FROM owned o,complete WHERE complete.ok;
$$;
REVOKE ALL ON FUNCTION migo_d6b3_gate.held_windows() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION migo_d6b3_gate.held_windows() TO migo_d6b3_a,migo_d6b3_b;

CREATE POLICY d6b3_guard ON migo_d5_availability.edition FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_guard ON migo_d5_availability.publication FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_guard ON migo_d5_availability.resource_scope FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id'));
CREATE POLICY d6b3_scoped ON migo_d5_availability.edition FOR SELECT TO migo_d6b3_a,migo_d6b3_b
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id')
           AND EXISTS (SELECT FROM migo_d6b3_gate.held_windows()));
CREATE POLICY d6b3_scoped ON migo_d5_availability.publication FOR SELECT TO migo_d6b3_a,migo_d6b3_b
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id')
           AND EXISTS (SELECT FROM migo_d6b3_gate.held_windows()));
CREATE POLICY d6b3_scoped ON migo_d5_availability.resource_scope FOR SELECT TO migo_d6b3_a,migo_d6b3_b
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id')
           AND resource_id IN (SELECT h.resource_id FROM migo_d6b3_gate.held_windows() h));
CREATE POLICY d6b3_scoped ON migo_d5_availability.effective_window FOR SELECT TO migo_d6b3_a,migo_d6b3_b
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d6b3_venue_id')
           AND resource_id IN (SELECT h.resource_id FROM migo_d6b3_gate.held_windows() h));
CREATE POLICY d6b3_guard ON migo_catalog.venue FOR SELECT TO migo_d6b3_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d6b3_venue_id')
           AND migo_d6b3_gate.allowed_org(tenant_id));
CREATE POLICY d6b3_scoped ON migo_catalog.venue FOR SELECT TO migo_d6b3_a,migo_d6b3_b
    USING (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d6b3_venue_id')
           AND migo_d6b3_gate.allowed_org(tenant_id)
           AND EXISTS (SELECT FROM migo_d6b3_gate.held_windows()));

GRANT SELECT (tenant_id,id,timezone_name) ON migo_catalog.venue TO migo_d6b3_a,migo_d6b3_b,migo_d6b3_guard;
GRANT SELECT (tenant_id,venue_id,revision,zone_name,horizon,valid_from,valid_until)
    ON migo_d5_availability.edition TO migo_d6b3_a,migo_d6b3_b,migo_d6b3_guard;
GRANT SELECT (tenant_id,venue_id,revision) ON migo_d5_availability.publication TO migo_d6b3_a,migo_d6b3_b,migo_d6b3_guard;
GRANT SELECT (tenant_id,venue_id,revision,resource_id)
    ON migo_d5_availability.resource_scope TO migo_d6b3_a,migo_d6b3_b,migo_d6b3_guard;
GRANT SELECT (open_count,break_count,closed_count)
    ON migo_d5_availability.resource_scope TO migo_d6b3_a,migo_d6b3_b;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,kind,ordinal,span)
    ON migo_d5_availability.effective_window TO migo_d6b3_a,migo_d6b3_b;

CREATE FUNCTION migo_d6b3_gate.read_exact_occupancy(p_kind text,p_revision bigint,p_take integer)
RETURNS TABLE(venue_id uuid, starts_at timestamptz, ends_at timestamptz, state text)
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    t uuid:=migo_catalog.tenant_scope();
    v uuid:=migo_session_store.scope_uuid('migo.d6b3_venue_id');
    b uuid:=migo_session_store.scope_uuid('migo.d6b3_booking_id');
    snap uuid:=migo_session_store.scope_uuid('migo.d6b3_snapshot_id');
    r uuid;
    span tstzrange;
    observed timestamptz:=pg_catalog.clock_timestamp();
BEGIN
    -- Вид и версия не задают ни interval, ни resource, ни отдельный ignore ID.
    WITH owned AS MATERIALIZED (SELECT * FROM migo_d6b3_gate.held_windows())
    SELECT h.resource_id,h.during INTO r,span FROM owned h
      WHERE h.kind=p_kind AND NOT EXISTS (
        SELECT FROM owned needed WHERE NOT EXISTS (SELECT FROM pg_catalog.pg_locks l
          WHERE l.pid=pg_catalog.pg_backend_pid() AND l.locktype='advisory' AND l.classid=184161053
            AND l.objid::bigint=(pg_catalog.hashtext(t::text||':'||needed.resource_id::text)::bigint & 4294967295)
            AND l.objsubid=2 AND l.granted AND l.mode='ExclusiveLock'));
    IF r IS NULL OR p_take IS NULL OR p_take NOT BETWEEN 1 AND 257 OR p_revision IS NULL
       OR NOT EXISTS (
          SELECT FROM migo_d5_availability.edition e
          JOIN migo_catalog.venue z ON (z.tenant_id,z.id,z.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
          JOIN migo_d5_availability.resource_scope s ON (s.tenant_id,s.venue_id,s.revision,s.resource_id)
                                                     =(e.tenant_id,e.venue_id,e.revision,r)
          WHERE (e.tenant_id,e.venue_id,e.revision)=(t,v,p_revision)
            AND e.revision=(SELECT max(p.revision) FROM migo_d5_availability.publication p WHERE (p.tenant_id,p.venue_id)=(t,v))
            AND e.valid_from<=observed AND observed<e.valid_until AND e.horizon @> span) THEN
        RAISE insufficient_privilege USING MESSAGE='D6B3 scoped occupancy is not available';
    END IF;

    RETURN QUERY SELECT a.venue_id,
        greatest(pg_catalog.lower(a.during),pg_catalog.lower(span)),
        least(pg_catalog.upper(a.during),pg_catalog.upper(span)),a.state
      FROM migo_booking.allocation a
      WHERE a.tenant_id=t AND a.resource_id=r AND a.during && span
        AND a.state IN ('held','confirmed')
        AND NOT (a.state='held' AND (a.booking_id,a.snapshot_id,a.venue_id,a.kind,a.during)=(b,snap,v,p_kind,span))
      ORDER BY pg_catalog.lower(a.during),pg_catalog.upper(a.during),a.venue_id
      LIMIT p_take;
END;
$$;
REVOKE ALL ON FUNCTION migo_d6b3_gate.read_exact_occupancy(text,bigint,integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION migo_d6b3_gate.read_exact_occupancy(text,bigint,integer) TO migo_d6b3_a,migo_d6b3_b;
