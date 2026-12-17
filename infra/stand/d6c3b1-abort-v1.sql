-- Только отдельный disposable Stand. У экспортированной функции принципиально нет успешного исхода.
CREATE SCHEMA migo_d6c3b1_fixture;
REVOKE ALL ON SCHEMA migo_d6c3b1_fixture FROM PUBLIC;

CREATE FUNCTION migo_d6c3b1_fixture.tenant() RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE WHEN SESSION_USER='migo_d6c3b1_a1'
           THEN '10000000-0000-0000-0000-000000000001'::uuid ELSE NULL::uuid END;
$$;
CREATE FUNCTION migo_d6c3b1_fixture.venue() RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE WHEN SESSION_USER='migo_d6c3b1_a1'
           THEN '20000000-0000-0000-0000-000000000001'::uuid ELSE NULL::uuid END;
$$;

GRANT USAGE ON SCHEMA migo_d6c3b1_fixture,migo_booking,migo_catalog,migo_session_store,migo_d2_scope,
    migo_c1_read,migo_d6b2_fixture TO migo_d6c3b1_guard;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,account_id,admission_id,venue_id)
    ON migo_d2_scope.venue_admission,migo_d6b2_fixture.permit TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,enabled) ON migo_c1_read.tenant_state TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,account_id,venue_id,active) ON migo_c1_read.venue_grant TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,venue_id) ON migo_c1_read.venue_calendar_projection TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,id,current_snapshot_id,holder_venue_id,holder_account_id,holder_admission_id,state,expires_at,expired_at,xmin),
      UPDATE (state) ON migo_booking.booking TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,booking_id,id,venue_id,coach_required) ON migo_booking.booking_snapshot TO migo_d6c3b1_guard;
GRANT SELECT (tenant_id,venue_id,booking_id,snapshot_id,kind,resource_id,during,state,xmin),
      UPDATE (state) ON migo_booking.allocation TO migo_d6c3b1_guard;

CREATE POLICY d6c3b1_read ON migo_session_store.membership_admission FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6c3b1_read ON migo_session_store.verified_session FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d6c3b1_read ON migo_d2_scope.venue_admission FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND account_id=migo_session_store.scope_uuid('migo.session_subject_id') AND venue_id=migo_d6c3b1_fixture.venue());
CREATE POLICY d6c3b1_read ON migo_d6b2_fixture.permit FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND account_id=migo_session_store.scope_uuid('migo.session_subject_id') AND venue_id=migo_d6c3b1_fixture.venue());
CREATE POLICY d6c3b1_read ON migo_c1_read.tenant_state FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant());
CREATE POLICY d6c3b1_read ON migo_c1_read.venue_grant FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND account_id=migo_session_store.scope_uuid('migo.session_subject_id') AND venue_id=migo_d6c3b1_fixture.venue());
CREATE POLICY d6c3b1_read ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant() AND venue_id=migo_d6c3b1_fixture.venue());
CREATE POLICY d6c3b1_read ON migo_booking.booking FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant() AND holder_venue_id=migo_d6c3b1_fixture.venue());
CREATE POLICY d6c3b1_read ON migo_booking.booking_snapshot FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant() AND venue_id=migo_d6c3b1_fixture.venue());
CREATE POLICY d6c3b1_read ON migo_booking.allocation FOR SELECT TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant() AND venue_id=migo_d6c3b1_fixture.venue());
CREATE POLICY d6c3b1_expire ON migo_booking.booking FOR UPDATE TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND holder_venue_id=migo_d6c3b1_fixture.venue() AND state='held')
  WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND holder_venue_id=migo_d6c3b1_fixture.venue() AND state='expired');
CREATE POLICY d6c3b1_expire ON migo_booking.allocation FOR UPDATE TO migo_d6c3b1_guard
  USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND venue_id=migo_d6c3b1_fixture.venue() AND state='held')
  WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c3b1_fixture.tenant()
         AND venue_id=migo_d6c3b1_fixture.venue() AND state='released');

CREATE FUNCTION migo_d6c3b1_fixture.live_hold(p_session uuid,p_observed timestamptz) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (
        SELECT FROM migo_session_store.verified_session j
        JOIN migo_session_store.membership_admission m USING (tenant_id,account_id,admission_id)
        JOIN migo_d2_scope.venue_admission a USING (tenant_id,account_id,admission_id)
        JOIN migo_c1_read.tenant_state t ON t.tenant_id=a.tenant_id AND t.enabled
        JOIN migo_c1_read.venue_grant g ON (g.tenant_id,g.account_id,g.venue_id)=(a.tenant_id,a.account_id,a.venue_id) AND g.active
        JOIN migo_c1_read.venue_calendar_projection v ON (v.tenant_id,v.venue_id)=(a.tenant_id,a.venue_id)
        JOIN migo_d6b2_fixture.permit p ON (p.tenant_id,p.account_id,p.admission_id,p.venue_id)=
            (a.tenant_id,a.account_id,a.admission_id,a.venue_id)
        WHERE j.tenant_id=migo_d6c3b1_fixture.tenant()
          AND j.account_id=migo_session_store.scope_uuid('migo.session_subject_id')
          AND a.venue_id=migo_d6c3b1_fixture.venue() AND j.session_id=p_session
          AND j.revoked_at IS NULL AND m.revoked_at IS NULL AND m.admitted_at<=j.starts_at
          AND j.starts_at<=p_observed AND p_observed<j.expires_at);
$$;

-- Не принимает ID прежней брони; обе allocations доказывают существующее типизированное placement через D3 FK.
CREATE FUNCTION migo_d6c3b1_fixture.exact_pair(p_court uuid,p_coach uuid,p_court_span tstzrange,p_coach_span tstzrange)
RETURNS TABLE(id uuid,snapshot uuid,deadline timestamptz,holder uuid,admission uuid)
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT b.id,b.current_snapshot_id,b.expires_at,b.holder_account_id,b.holder_admission_id
    FROM migo_booking.allocation c
    JOIN migo_booking.booking b ON (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)=
                                   (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
    JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id,s.venue_id)=
                                   (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
    JOIN migo_booking.allocation h ON (h.tenant_id,h.booking_id,h.snapshot_id,h.venue_id)=
                                   (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
    WHERE c.tenant_id=migo_d6c3b1_fixture.tenant() AND c.venue_id=migo_d6c3b1_fixture.venue()
      AND s.coach_required AND b.state='held'
      AND b.holder_account_id<>migo_session_store.scope_uuid('migo.session_subject_id')
      AND (c.kind,c.resource_id,c.during,c.state)=('court',p_court,p_court_span,'held')
      AND (h.kind,h.resource_id,h.during,h.state)=('coach',p_coach,p_coach_span,'held')
      AND (SELECT count(*) FROM migo_booking.allocation a WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=
                                   (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id))=2
    LIMIT 2;
$$;

CREATE FUNCTION migo_d6c3b1_fixture.abort_expired_pair(p_venue uuid,p_court uuid,p_coach uuid,
    p_court_span tstzrange,p_coach_span tstzrange,p_session uuid) RETURNS void
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET lock_timeout='2500ms' AS $$
DECLARE
    t uuid:=migo_d6c3b1_fixture.tenant();
    v uuid:=migo_d6c3b1_fixture.venue();
    target record;
    observed timestamptz;
    changed bigint;
    write_xid xid;
    resource_key int;
BEGIN
    IF pg_catalog.current_setting('transaction_read_only')<>'off'
       OR pg_catalog.current_setting('transaction_isolation')<>'read committed'
       OR t IS NULL OR t IS DISTINCT FROM migo_catalog.tenant_scope()
       OR v IS NULL OR v IS DISTINCT FROM p_venue
       OR p_court IS NULL OR p_coach IS NULL OR p_court=p_coach OR p_session IS NULL
       OR p_court_span IS NULL OR p_coach_span IS NULL
       OR EXISTS (SELECT FROM unnest(ARRAY[p_court_span,p_coach_span]) w(span)
          WHERE pg_catalog.isempty(w.span) OR NOT pg_catalog.lower_inc(w.span) OR pg_catalog.upper_inc(w.span)
             OR pg_catalog.lower_inf(w.span) OR pg_catalog.upper_inf(w.span)
             OR NOT pg_catalog.isfinite(pg_catalog.lower(w.span)) OR NOT pg_catalog.isfinite(pg_catalog.upper(w.span)))
       OR NOT migo_d6c3b1_fixture.live_hold(p_session,pg_catalog.clock_timestamp()) THEN
        RAISE insufficient_privilege USING MESSAGE='D6C3B1 fixture request denied';
    END IF;
    PERFORM pg_catalog.pg_advisory_xact_lock(184161052,pg_catalog.hashtext(t::text));
    IF NOT migo_d6c3b1_fixture.live_hold(p_session,pg_catalog.clock_timestamp()) THEN
        RAISE insufficient_privilege USING MESSAGE='D6C3B1 fixture request denied';
    END IF;
    -- До resource locks доказаны точные same-venue FK и два kind. Не резервируем произвольные входные ключи.
    SELECT * INTO target FROM migo_d6c3b1_fixture.exact_pair(p_court,p_coach,p_court_span,p_coach_span);
    IF NOT FOUND OR 1<>(SELECT count(*) FROM migo_d6c3b1_fixture.exact_pair(p_court,p_coach,p_court_span,p_coach_span)) THEN
        RAISE insufficient_privilege USING MESSAGE='D6C3B1 fixture request denied';
    END IF;
    FOR resource_key IN SELECT DISTINCT pg_catalog.hashtext(t::text||':'||u.r::text) AS key
        FROM unnest(ARRAY[p_court,p_coach]) u(r) ORDER BY key LOOP
        PERFORM pg_catalog.pg_advisory_xact_lock(184161053,resource_key);
        -- TTL меняется даже под tenant gate. После ожидания первого ключа нельзя брать второй по старому допуску.
        IF NOT migo_d6c3b1_fixture.live_hold(p_session,pg_catalog.clock_timestamp()) THEN
            RAISE insufficient_privilege USING MESSAGE='D6C3B1 fixture request denied';
        END IF;
    END LOOP;
    observed:=pg_catalog.clock_timestamp();
    IF NOT migo_d6c3b1_fixture.live_hold(p_session,observed)
       OR NOT EXISTS (SELECT FROM migo_d6c3b1_fixture.exact_pair(p_court,p_coach,p_court_span,p_coach_span) p
                      WHERE (p.id,p.snapshot,p.deadline,p.holder,p.admission)=
                         (target.id,target.snapshot,target.deadline,target.holder,target.admission)) THEN
        RAISE insufficient_privilege USING MESSAGE='D6C3B1 fixture request denied';
    END IF;
    PERFORM b.id FROM migo_booking.booking b
      WHERE (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)=(t,target.id,target.snapshot,v)
        AND b.state='held' FOR UPDATE OF b;
    observed:=pg_catalog.clock_timestamp();
    IF NOT FOUND OR target.deadline>observed OR NOT migo_d6c3b1_fixture.live_hold(p_session,observed)
       OR NOT EXISTS (SELECT FROM migo_d6c3b1_fixture.exact_pair(p_court,p_coach,p_court_span,p_coach_span) p
                       WHERE (p.id,p.snapshot,p.deadline,p.holder,p.admission)=
                         (target.id,target.snapshot,target.deadline,target.holder,target.admission)) THEN
        RAISE insufficient_privilege USING MESSAGE='D6C3B1 fixture request denied';
    END IF;
    -- expired_at задаёт прежний D6 trigger, у guard нет такой UPDATE-колонки. Дальше ни одного успешного RETURN.
    UPDATE migo_booking.booking AS b SET state='expired'
    WHERE (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)=(t,target.id,target.snapshot,v)
      AND b.state='held' AND b.expires_at=target.deadline;
    GET DIAGNOSTICS changed=ROW_COUNT;
    IF changed<>1 THEN RAISE check_violation USING MESSAGE='D6C3B1 incomplete witness', CONSTRAINT='d6c3b1_witness_incomplete'; END IF;
    UPDATE migo_booking.allocation AS a SET state='released'
    WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=(t,target.id,target.snapshot,v) AND a.state='held'
      AND ( (a.kind,a.resource_id,a.during)=('court',p_court,p_court_span)
         OR (a.kind,a.resource_id,a.during)=('coach',p_coach,p_coach_span) );
    GET DIAGNOSTICS changed=ROW_COUNT;
    write_xid:=pg_catalog.pg_current_xact_id()::xid;
    IF changed<>2
       OR NOT EXISTS (SELECT FROM migo_booking.booking b
          WHERE (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)=(t,target.id,target.snapshot,v)
            AND b.xmin=write_xid AND b.state='expired' AND b.expires_at=target.deadline AND b.expired_at>=observed
            AND (b.holder_account_id,b.holder_admission_id)=(target.holder,target.admission))
       OR 2<>(SELECT count(*) FROM migo_booking.allocation a
          WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=(t,target.id,target.snapshot,v)
            AND a.xmin=write_xid AND a.state='released'
            AND ( (a.kind,a.resource_id,a.during)=('court',p_court,p_court_span)
               OR (a.kind,a.resource_id,a.during)=('coach',p_coach,p_coach_span) )) THEN
        RAISE check_violation USING MESSAGE='D6C3B1 incomplete witness', CONSTRAINT='d6c3b1_witness_incomplete';
    END IF;
    RAISE check_violation USING MESSAGE='D6C3B1 mandatory provisional rollback', CONSTRAINT='d6c3b1_provisional_rollback';
END;
$$;

REVOKE ALL ON FUNCTION migo_d6c3b1_fixture.tenant(),migo_d6c3b1_fixture.venue(),
    migo_d6c3b1_fixture.live_hold(uuid,timestamptz),migo_d6c3b1_fixture.exact_pair(uuid,uuid,tstzrange,tstzrange),
    migo_d6c3b1_fixture.abort_expired_pair(uuid,uuid,uuid,tstzrange,tstzrange,uuid) FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_d6c3b1_fixture TO migo_d6c3b1_a1;
GRANT EXECUTE ON FUNCTION migo_d6c3b1_fixture.abort_expired_pair(uuid,uuid,uuid,tstzrange,tstzrange,uuid) TO migo_d6c3b1_a1;
