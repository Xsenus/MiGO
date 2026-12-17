-- Только disposable D6C2 fixture. Не EF Up, не runtime registration и не authority на запись.
CREATE SCHEMA migo_d6c2_gate;
REVOKE ALL ON SCHEMA migo_d6c2_gate FROM PUBLIC;

CREATE FUNCTION migo_d6c2_gate.actor_tenant() RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE SESSION_USER
        WHEN 'migo_d6c2_a' THEN '10000000-0000-0000-0000-000000000001'::uuid
        WHEN 'migo_d6c2_b' THEN '10000000-0000-0000-0000-000000000002'::uuid
    END;
$$;

GRANT USAGE ON SCHEMA migo_booking,migo_c1_read,migo_catalog,migo_d2_scope,migo_d5_availability,migo_d6b2_fixture,migo_d6c2_gate,migo_session_store TO migo_d6c2_guard;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_d6c2_guard;

GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at) ON migo_session_store.membership_admission TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_session_store.membership_admission FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at) ON migo_session_store.verified_session TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_session_store.verified_session FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d2_scope.venue_admission TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_d2_scope.venue_admission FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id') AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,enabled) ON migo_c1_read.tenant_state TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_c1_read.tenant_state FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant());
GRANT SELECT (tenant_id,account_id,venue_id,active) ON migo_c1_read.venue_grant TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_c1_read.venue_grant FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id') AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,venue_id) ON migo_c1_read.venue_calendar_projection TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d6b2_fixture.permit TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_d6b2_fixture.permit FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id') AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,id,timezone_name) ON migo_catalog.venue TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_catalog.venue FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_venue_id) ON migo_booking.booking TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_booking.booking FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND holder_venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,booking_id,id,venue_id,coach_required) ON migo_booking.booking_snapshot TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_booking.booking_snapshot FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,booking_id,snapshot_id,venue_id,kind,resource_id,during,state) ON migo_booking.allocation TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_booking.allocation FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,venue_id,revision) ON migo_d5_availability.publication TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_d5_availability.publication FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,venue_id,revision,zone_name,valid_from,valid_until,horizon) ON migo_d5_availability.edition TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_d5_availability.edition FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,venue_id,revision,resource_id,open_count,break_count,closed_count) ON migo_d5_availability.resource_scope TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_d5_availability.resource_scope FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));
GRANT SELECT (tenant_id,venue_id,revision,resource_id,kind,ordinal,span) ON migo_d5_availability.effective_window TO migo_d6c2_guard;
CREATE POLICY d6c2_observe ON migo_d5_availability.effective_window FOR SELECT TO migo_d6c2_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND tenant_id=migo_d6c2_gate.actor_tenant() AND venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id'));

CREATE FUNCTION migo_d6c2_gate.live_hold(p_session uuid,p_now timestamptz) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (
        SELECT FROM migo_session_store.verified_session j
        JOIN migo_session_store.membership_admission m ON (m.tenant_id,m.account_id,m.admission_id)=
            (j.tenant_id,j.account_id,j.admission_id)
        JOIN migo_d2_scope.venue_admission a ON (a.tenant_id,a.account_id,a.admission_id)=
            (j.tenant_id,j.account_id,j.admission_id)
        JOIN migo_c1_read.tenant_state t ON t.tenant_id=a.tenant_id AND t.enabled
        JOIN migo_c1_read.venue_grant g ON (g.tenant_id,g.account_id,g.venue_id)=
            (a.tenant_id,a.account_id,a.venue_id) AND g.active
        JOIN migo_c1_read.venue_calendar_projection v ON (v.tenant_id,v.venue_id)=(a.tenant_id,a.venue_id)
        JOIN migo_d6b2_fixture.permit p ON (p.tenant_id,p.account_id,p.admission_id,p.venue_id)=
            (a.tenant_id,a.account_id,a.admission_id,a.venue_id)
        WHERE j.tenant_id=migo_d6c2_gate.actor_tenant()
          AND j.account_id=migo_session_store.scope_uuid('migo.session_subject_id')
          AND a.venue_id=migo_session_store.scope_uuid('migo.d6c2_venue_id') AND j.session_id=p_session
          AND j.revoked_at IS NULL AND m.revoked_at IS NULL AND m.admitted_at<=j.starts_at
          AND j.starts_at<=p_now AND p_now<j.expires_at);
$$;

-- До locks отсеиваем несуществующую/чужую или неполную пару. FK allocation уже удостоверяет
-- тип и размещение ресурса в этом venue. NULL только для внутреннего pre-lock снимка, не TTL-допуск.
CREATE FUNCTION migo_d6c2_gate.exact_pair(p_venue uuid,p_court uuid,p_coach uuid,
    p_court_span tstzrange,p_coach_span tstzrange,p_observed timestamptz) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (
        SELECT FROM migo_booking.allocation c
        JOIN migo_booking.booking b ON (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)=
                                       (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
        JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id,s.venue_id)=
                                       (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
        JOIN migo_booking.allocation h ON (h.tenant_id,h.booking_id,h.snapshot_id,h.venue_id)=
                                       (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
        WHERE c.tenant_id=migo_d6c2_gate.actor_tenant() AND c.venue_id=p_venue AND s.coach_required
          AND b.holder_account_id<>migo_session_store.scope_uuid('migo.session_subject_id') AND b.state='held'
          AND (p_observed IS NULL OR b.expires_at<=p_observed)
          AND (c.kind,c.resource_id,c.during,c.state)=('court',p_court,p_court_span,'held')
          AND (h.kind,h.resource_id,h.during,h.state)=('coach',p_coach,p_coach_span,'held')
          AND (SELECT count(*) FROM migo_booking.allocation a WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=
                                       (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id))=2
    );
$$;

-- Один бит для доверенного fixture caller: true — факт точной чужой истёкшей пары при узком текущем
-- D5 предикате. Нет права освобождать, доступности слота, сведения об иных филиалах или идентификаторов.
CREATE FUNCTION migo_d6c2_gate.observe(p_venue uuid,p_court uuid,p_coach uuid,
    p_court_span tstzrange,p_coach_span tstzrange,p_session uuid) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET lock_timeout='2500ms' AS $$
DECLARE
    t uuid:=migo_d6c2_gate.actor_tenant();
    v uuid:=migo_session_store.scope_uuid('migo.d6c2_venue_id');
    subject uuid:=migo_session_store.scope_uuid('migo.session_subject_id');
    observed timestamptz;
    resource_key int;
BEGIN
    IF pg_catalog.current_setting('transaction_read_only')<>'on'
       OR pg_catalog.current_setting('transaction_isolation')<>'read committed'
       OR t IS NULL OR t IS DISTINCT FROM migo_catalog.tenant_scope()
       OR v IS NULL OR v IS DISTINCT FROM p_venue OR subject IS NULL OR p_session IS NULL
       OR p_court IS NULL OR p_coach IS NULL OR p_court=p_coach
       OR p_court_span IS NULL OR p_coach_span IS NULL
       OR EXISTS (SELECT FROM unnest(ARRAY[p_court_span,p_coach_span]) w(span)
          WHERE pg_catalog.isempty(w.span) OR NOT pg_catalog.lower_inc(w.span) OR pg_catalog.upper_inc(w.span)
             OR pg_catalog.lower_inf(w.span) OR pg_catalog.upper_inf(w.span)
             OR NOT pg_catalog.isfinite(pg_catalog.lower(w.span)) OR NOT pg_catalog.isfinite(pg_catalog.upper(w.span)))
       OR NOT migo_d6c2_gate.live_hold(p_session,pg_catalog.clock_timestamp()) THEN
        RETURN false;
    END IF;

    -- Нельзя захватывать ключи из непроверенного request. TTL здесь намеренно ещё не критерий.
    IF NOT migo_d6c2_gate.exact_pair(p_venue,p_court,p_coach,p_court_span,p_coach_span,NULL)
        THEN RETURN false; END IF;

    -- Сами берём именно xact locks, не принимаем увиденный lock/pid от вызывающего за авторизацию.
    -- INTEGER keys совпадают с канонической книгой; сортируем и устраняем коллизии до захвата.
    PERFORM pg_catalog.pg_advisory_xact_lock(184161052,pg_catalog.hashtext(t::text));
    -- Tenant wait может пережить отзыв/TTL claimant или изменение искомой пары. Ресурсы пока не трогаем.
    observed:=pg_catalog.clock_timestamp();
    IF NOT migo_d6c2_gate.live_hold(p_session,observed)
       OR NOT migo_d6c2_gate.exact_pair(p_venue,p_court,p_coach,p_court_span,p_coach_span,NULL) THEN
        RETURN false;
    END IF;
    FOR resource_key IN SELECT DISTINCT pg_catalog.hashtext(t::text||':'||u.r::text) AS k
        FROM unnest(ARRAY[p_court,p_coach]) u(r) ORDER BY k LOOP
        PERFORM pg_catalog.pg_advisory_xact_lock(184161053,resource_key);
    END LOOP;
    observed:=pg_catalog.clock_timestamp();
    IF NOT migo_d6c2_gate.live_hold(p_session,observed) THEN RETURN false; END IF;

    IF NOT migo_d6c2_gate.exact_pair(p_venue,p_court,p_coach,p_court_span,p_coach_span,observed)
        THEN RETURN false; END IF;

    -- Заведомо узкая, как в B4B, проверка одного opening на каждое padded окно. Не AvailabilityGate и не eligibility.
    RETURN (
        WITH latest AS MATERIALIZED (
            SELECT max(p.revision) revision FROM migo_d5_availability.publication p
            WHERE p.tenant_id=t AND p.venue_id=v
        ), edition AS MATERIALIZED (
            SELECT e.tenant_id,e.venue_id,e.revision,e.horizon FROM latest l JOIN migo_d5_availability.edition e
              ON (e.tenant_id,e.venue_id,e.revision)=(t,v,l.revision)
            JOIN migo_catalog.venue z ON (z.tenant_id,z.id,z.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
            WHERE e.valid_from<=observed AND observed<e.valid_until
        )
        SELECT count(*)=2
        FROM (VALUES (p_court,p_court_span),(p_coach,p_coach_span)) q(resource,span)
        CROSS JOIN edition e
        JOIN migo_d5_availability.resource_scope r
          ON (r.tenant_id,r.venue_id,r.revision,r.resource_id)=(e.tenant_id,e.venue_id,e.revision,q.resource)
        CROSS JOIN LATERAL (
            SELECT count(*) FILTER (WHERE w.kind=1) opens,count(*) FILTER (WHERE w.kind=2) breaks,
                   count(*) FILTER (WHERE w.kind=3) closed,
                   max(w.ordinal) FILTER (WHERE w.kind=1) mo,max(w.ordinal) FILTER (WHERE w.kind=2) mb,
                   max(w.ordinal) FILTER (WHERE w.kind=3) mc,bool_and(e.horizon @> w.span) inside,
                   bool_or(w.kind=1 AND w.span @> q.span) covered,
                   bool_or(w.kind IN (2,3) AND w.span && q.span) interrupted
            FROM migo_d5_availability.effective_window w
            WHERE (w.tenant_id,w.venue_id,w.revision,w.resource_id)=(e.tenant_id,e.venue_id,e.revision,q.resource)
        ) windows
        WHERE e.horizon @> q.span AND (opens,breaks,closed)=(r.open_count,r.break_count,r.closed_count)
          AND (coalesce(mo,0),coalesce(mb,0),coalesce(mc,0))=(r.open_count,r.break_count,r.closed_count)
          AND inside AND covered AND NOT interrupted
    );
END;
$$;

REVOKE ALL ON FUNCTION migo_d6c2_gate.actor_tenant(),migo_d6c2_gate.live_hold(uuid,timestamptz),
    migo_d6c2_gate.exact_pair(uuid,uuid,uuid,tstzrange,tstzrange,timestamptz),
    migo_d6c2_gate.observe(uuid,uuid,uuid,tstzrange,tstzrange,uuid) FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_d6c2_gate TO migo_d6c2_a,migo_d6c2_b;
GRANT EXECUTE ON FUNCTION migo_d6c2_gate.observe(uuid,uuid,uuid,tstzrange,tstzrange,uuid) TO migo_d6c2_a,migo_d6c2_b;
