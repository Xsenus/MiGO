-- У функций без внешнего EXECUTE только фиксированный SQL. GUC — адрес цели, не доказательство полномочий.
CREATE FUNCTION migo_d6b4b_exec.current_target()
RETURNS TABLE(tenant_id uuid,venue_id uuid,booking_id uuid,snapshot_id uuid,principal_id uuid,admission_id uuid,
              phase text,deadline timestamptz,coach_required boolean)
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    WITH ctx AS MATERIALIZED (
        SELECT migo_catalog.tenant_scope() t,migo_session_store.scope_uuid('migo.session_subject_id') p,
            migo_session_store.scope_uuid('migo.d6b4b_venue_id') v,migo_session_store.scope_uuid('migo.d6b4b_booking_id') b,
            migo_session_store.scope_uuid('migo.d6b4b_snapshot_id') s,migo_session_store.scope_uuid('migo.d6b4b_session_id') j,
            pg_catalog.clock_timestamp() observed
    )
    SELECT h.tenant_id,s.venue_id,h.id,s.id,h.holder_account_id,h.holder_admission_id,h.state,h.expires_at,s.coach_required
    FROM ctx x JOIN migo_booking.booking h ON (h.tenant_id,h.id,h.current_snapshot_id,h.holder_venue_id,h.holder_account_id)
                                             =(x.t,x.b,x.s,x.v,x.p)
    JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id,s.venue_id)=(x.t,x.b,x.s,x.v)
    JOIN migo_session_store.verified_session j ON (j.tenant_id,j.account_id,j.admission_id,j.session_id)
                                              =(x.t,x.p,h.holder_admission_id,x.j)
    JOIN migo_session_store.membership_admission m ON (m.tenant_id,m.account_id,m.admission_id)
                                                   =(j.tenant_id,j.account_id,j.admission_id)
    JOIN migo_d2_scope.venue_admission a ON (a.tenant_id,a.account_id,a.admission_id,a.venue_id)=(x.t,x.p,j.admission_id,x.v)
    JOIN migo_c1_read.tenant_state t ON t.tenant_id=x.t AND t.enabled
    JOIN migo_c1_read.venue_grant g ON (g.tenant_id,g.account_id,g.venue_id)=(x.t,x.p,x.v) AND g.active
    JOIN migo_d4_confirm.venue_permission p ON (p.tenant_id,p.principal_id,p.admission_id,p.venue_id)
                                             =(x.t,x.p,j.admission_id,x.v) AND p.revoked_at IS NULL
    WHERE migo_d6b4b_gate.allowed_org(x.t) AND h.state IN ('held','confirmed')
      AND j.revoked_at IS NULL AND m.revoked_at IS NULL AND m.admitted_at<=j.starts_at
      AND j.starts_at<=x.observed AND x.observed<j.expires_at
      AND EXISTS (SELECT FROM pg_catalog.pg_locks l
            WHERE l.pid=pg_catalog.pg_backend_pid() AND l.locktype='advisory' AND l.classid=184161052
              AND l.objid::bigint=(pg_catalog.hashtext(x.t::text)::bigint & 4294967295)
              AND l.objsubid=2 AND l.granted AND l.mode='ExclusiveLock');
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.current_target() FROM PUBLIC;

CREATE FUNCTION migo_d6b4b_exec.intent(t uuid,v uuid,b uuid,s uuid,p uuid,a uuid) RETURNS bytea
LANGUAGE sql IMMUTABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT pg_catalog.sha256(pg_catalog.convert_to('stand-promote-enrolled:v1/'||t||'/'||v||'/'||b||'/'||s||'/'||p||'/'||a,'UTF8'));
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.intent(uuid,uuid,uuid,uuid,uuid,uuid) FROM PUBLIC;

CREATE FUNCTION migo_d6b4b_exec.policy_ok(p_revision bigint,p_phase text,p_pending boolean) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    WITH live AS MATERIALIZED (
        SELECT y.* FROM migo_d6b4b_exec.current_target() y
        WHERE y.phase=p_phase AND pg_catalog.clock_timestamp()<y.deadline
    ), claims AS MATERIALIZED (
        SELECT a.tenant_id,a.venue_id,a.booking_id,a.snapshot_id,a.kind,a.resource_id,a.state,a.during,a.xmin,y.coach_required
        FROM live y JOIN migo_booking.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)
                                                  =(y.tenant_id,y.booking_id,y.snapshot_id,y.venue_id)
    ), complete AS (
        SELECT count(*)=CASE WHEN bool_or(c.coach_required) THEN 2 ELSE 1 END
            AND count(*) FILTER (WHERE c.kind='court')=1
            AND count(*) FILTER (WHERE c.kind='coach')=CASE WHEN bool_or(c.coach_required) THEN 1 ELSE 0 END
            AND count(DISTINCT c.resource_id)=count(*) AND bool_and(c.state=p_phase)
            AND (NOT p_pending OR bool_and(c.xmin=pg_catalog.pg_current_xact_id_if_assigned()::xid)) ok
        FROM claims c
    ), clipped AS MATERIALIZED (
        SELECT c.*,e.horizon,rs.open_count,rs.break_count,rs.closed_count
        FROM claims c JOIN migo_d5_availability.edition e ON (e.tenant_id,e.venue_id,e.revision)=(c.tenant_id,c.venue_id,p_revision)
        JOIN migo_catalog.venue v ON (v.tenant_id,v.id,v.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
        JOIN migo_d5_availability.resource_scope rs ON (rs.tenant_id,rs.venue_id,rs.revision,rs.resource_id)
                                                    =(e.tenant_id,e.venue_id,e.revision,c.resource_id)
        WHERE e.revision=(SELECT max(p.revision) FROM migo_d5_availability.publication p
                          WHERE (p.tenant_id,p.venue_id)=(c.tenant_id,c.venue_id))
          AND e.valid_from<=pg_catalog.clock_timestamp() AND pg_catalog.clock_timestamp()<e.valid_until
          AND e.horizon @> c.during
    )
    SELECT coalesce((SELECT ok FROM complete),false)
           AND (SELECT count(*) FROM claims)=(SELECT count(*) FROM clipped)
           AND NOT EXISTS (SELECT FROM clipped q
             WHERE NOT EXISTS (SELECT FROM pg_catalog.pg_locks l
                  WHERE l.pid=pg_catalog.pg_backend_pid() AND l.locktype='advisory' AND l.classid=184161053
                    AND l.objid::bigint=(pg_catalog.hashtext(q.tenant_id::text||':'||q.resource_id::text)::bigint & 4294967295)
                    AND l.objsubid=2 AND l.granted AND l.mode='ExclusiveLock')
                OR NOT EXISTS (
                    SELECT FROM (
                        SELECT count(*) FILTER (WHERE w.kind=1) opens,count(*) FILTER (WHERE w.kind=2) breaks,
                               count(*) FILTER (WHERE w.kind=3) closed,
                               max(w.ordinal) FILTER (WHERE w.kind=1) mo,max(w.ordinal) FILTER (WHERE w.kind=2) mb,
                               max(w.ordinal) FILTER (WHERE w.kind=3) mc,
                               bool_and(q.horizon @> w.span) inside,
                               bool_or(w.kind=1 AND w.span @> q.during) covered,
                               bool_or(w.kind IN (2,3) AND w.span && q.during) interrupted
                         FROM migo_d5_availability.effective_window w
                         WHERE (w.tenant_id,w.venue_id,w.revision,w.resource_id)=(q.tenant_id,q.venue_id,p_revision,q.resource_id)
                    ) windows
                    WHERE (opens,breaks,closed)=(q.open_count,q.break_count,q.closed_count)
                      AND (coalesce(mo,0),coalesce(mb,0),coalesce(mc,0))=(q.open_count,q.break_count,q.closed_count)
                      AND inside AND covered AND NOT interrupted)
                OR EXISTS (SELECT FROM migo_booking.allocation occupied
                          WHERE occupied.tenant_id=q.tenant_id AND occupied.resource_id=q.resource_id
                            AND occupied.during && q.during AND occupied.state IN ('held','confirmed')
                            AND (occupied.booking_id,occupied.snapshot_id,occupied.venue_id,occupied.kind,occupied.during)
                                IS DISTINCT FROM (q.booking_id,q.snapshot_id,q.venue_id,q.kind,q.during)));
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.policy_ok(bigint,text,boolean) FROM PUBLIC;

-- 0: не выдаём факт ключа, 1: возможна проверка нового эффекта, 2: уже известная exact квитанция.
CREATE FUNCTION migo_d6b4b_exec.lookup(p_key text) RETURNS integer
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE q record;
        prior record;
BEGIN
    IF p_key IS NULL OR p_key COLLATE "C" !~ '^[A-Za-z0-9_-]{1,64}$' THEN RETURN 0; END IF;
    SELECT * INTO q FROM migo_d6b4b_exec.current_target();
    IF NOT FOUND THEN RETURN 0; END IF;
    SELECT r.venue_id,r.booking_id,r.snapshot_id,r.fingerprint INTO prior
      FROM migo_d4_confirm.receipt r
      WHERE (r.tenant_id,r.principal_id,r.operation,r.command_key)=(q.tenant_id,q.principal_id,'promote_enrolled_hold',p_key);
    IF FOUND THEN
        IF q.phase='confirmed' AND (prior.venue_id,prior.booking_id,prior.snapshot_id,prior.fingerprint)=
            (q.venue_id,q.booking_id,q.snapshot_id,migo_d6b4b_exec.intent(q.tenant_id,q.venue_id,q.booking_id,q.snapshot_id,
                                                                     q.principal_id,q.admission_id)) THEN RETURN 2; END IF;
        RETURN 0;
    END IF;
    RETURN CASE WHEN q.phase='held' AND pg_catalog.clock_timestamp()<q.deadline THEN 1 ELSE 0 END;
END;
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.lookup(text) FROM PUBLIC;

-- Commitment хранится только в этой попытке (не в receipt). Тот же holder может позже предъявить другую живую
-- D1 session для чтения committed результата, но не перепривязать ещё незавершённый SQL эффект.
CREATE FUNCTION migo_d6b4b_exec.session_mark(p_xid xid8) RETURNS bytea
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT pg_catalog.sha256(pg_catalog.convert_to('stand-enrolled-session:v1/'||p_xid::text||'/'||
        migo_session_store.scope_uuid('migo.d6b4b_session_id')::text,'UTF8'));
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.session_mark(xid8) FROM PUBLIC;

CREATE FUNCTION migo_d6b4b_exec.final_matches(p_booking uuid,p_snapshot uuid,p_key text DEFAULT NULL) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (
       SELECT FROM migo_d6b4b_exec.current_target() q
       JOIN migo_booking.booking b ON (b.tenant_id,b.id,b.current_snapshot_id)=(q.tenant_id,q.booking_id,q.snapshot_id)
       JOIN migo_d4_confirm.receipt r ON (r.tenant_id,r.venue_id,r.booking_id,r.snapshot_id,r.principal_id,r.operation)
                                        =(q.tenant_id,q.venue_id,q.booking_id,q.snapshot_id,q.principal_id,'promote_enrolled_hold')
       JOIN migo_d6b4b_exec.pending_scope w ON (w.attempt_xid,w.tenant_id,w.venue_id,w.booking_id,w.snapshot_id,w.principal_id,w.policy_revision)
           =(pg_catalog.pg_current_xact_id_if_assigned(),q.tenant_id,q.venue_id,q.booking_id,q.snapshot_id,q.principal_id,r.enrolled_policy_revision)
       WHERE (q.booking_id,q.snapshot_id)=(p_booking,p_snapshot) AND (p_key IS NULL OR r.command_key=p_key)
         AND w.session_mark=migo_d6b4b_exec.session_mark(w.attempt_xid)
         AND q.phase='confirmed' AND b.promoted_at<q.deadline AND pg_catalog.clock_timestamp()<q.deadline
         AND b.xmin=pg_catalog.pg_current_xact_id_if_assigned()::xid AND r.xmin=b.xmin
         AND r.fingerprint=migo_d6b4b_exec.intent(q.tenant_id,q.venue_id,q.booking_id,q.snapshot_id,q.principal_id,q.admission_id)
         AND migo_d6b4b_exec.policy_ok(r.enrolled_policy_revision,'confirmed',true));
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.final_matches(uuid,uuid,text) FROM PUBLIC;

CREATE FUNCTION migo_d6b4b_exec.apply(p_key text,p_revision bigint) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE q record;
        changed integer;
        initiating_xid xid8;
BEGIN
    IF pg_catalog.current_setting('transaction_read_only')<>'off'
       OR migo_d6b4b_exec.lookup(p_key)<>1 OR NOT migo_d6b4b_exec.policy_ok(p_revision,'held',false) THEN RETURN false; END IF;
    SELECT * INTO q FROM migo_d6b4b_exec.current_target();
    IF NOT FOUND THEN RETURN false; END IF;
    PERFORM b.id FROM migo_booking.booking b
       WHERE (b.tenant_id,b.id,b.current_snapshot_id)=(q.tenant_id,q.booking_id,q.snapshot_id) AND b.state='held'
       FOR UPDATE OF b;
    -- После row wait — новый snapshot authority/policy/TTL. Не доверяем результату Prepare или старому bool.
    IF NOT FOUND OR migo_d6b4b_exec.lookup(p_key)<>1
                 OR NOT migo_d6b4b_exec.policy_ok(p_revision,'held',false) THEN RETURN false; END IF;
    initiating_xid:=pg_catalog.pg_current_xact_id();
    INSERT INTO migo_d6b4b_exec.pending_scope
        (attempt_xid,tenant_id,venue_id,booking_id,snapshot_id,principal_id,policy_revision,session_mark)
    VALUES (initiating_xid,q.tenant_id,q.venue_id,q.booking_id,q.snapshot_id,q.principal_id,p_revision,
            migo_d6b4b_exec.session_mark(initiating_xid));
    UPDATE migo_booking.booking b SET state='confirmed'
     WHERE (b.tenant_id,b.id,b.current_snapshot_id)=(q.tenant_id,q.booking_id,q.snapshot_id) AND b.state='held';
    GET DIAGNOSTICS changed=ROW_COUNT;
    IF changed<>1 THEN RAISE check_violation USING MESSAGE='D6B4B exact root refused'; END IF;
    UPDATE migo_booking.allocation a SET state='confirmed'
     WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=(q.tenant_id,q.booking_id,q.snapshot_id,q.venue_id)
       AND a.state='held';
    GET DIAGNOSTICS changed=ROW_COUNT;
    IF changed<>(CASE WHEN q.coach_required THEN 2 ELSE 1 END) THEN
        RAISE check_violation USING MESSAGE='D6B4B exact pair refused';
    END IF;
    INSERT INTO migo_d4_confirm.receipt(tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id,
                                       enrolled_policy_revision)
    VALUES (q.tenant_id,q.principal_id,'promote_enrolled_hold',p_key,
            migo_d6b4b_exec.intent(q.tenant_id,q.venue_id,q.booking_id,q.snapshot_id,q.principal_id,q.admission_id),
            q.venue_id,q.booking_id,q.snapshot_id,p_revision);
    IF NOT migo_d6b4b_exec.final_matches(q.booking_id,q.snapshot_id,p_key) THEN
        RAISE check_violation USING MESSAGE='D6B4B pending authority changed', CONSTRAINT='d6b4b_precommit';
    END IF;
    RETURN true;
END;
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.apply(text,bigint) FROM PUBLIC;

-- В адаптере вызывается непосредственно перед COMMIT; проверяется текущий XID записи, не переносимый флаг.
CREATE FUNCTION migo_d6b4b_exec.pending_valid(p_key text) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT p_key IS NOT NULL AND migo_d6b4b_exec.final_matches(
         migo_session_store.scope_uuid('migo.d6b4b_booking_id'),migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'),p_key);
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.pending_valid(text) FROM PUBLIC;

CREATE FUNCTION migo_d6b4b_exec.commit_guard() RETURNS trigger
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF migo_catalog.tenant_scope() IS DISTINCT FROM NEW.tenant_id
       OR migo_session_store.scope_uuid('migo.d6b4b_venue_id') IS DISTINCT FROM NEW.holder_venue_id
       OR migo_session_store.scope_uuid('migo.session_subject_id') IS DISTINCT FROM NEW.holder_account_id
       OR NOT migo_d6b4b_exec.final_matches(NEW.id,NEW.current_snapshot_id) THEN
        RAISE check_violation USING MESSAGE='D6B4B commit authority changed', CONSTRAINT='d6b4b_precommit';
    END IF;
    DELETE FROM migo_d6b4b_exec.pending_scope w
    WHERE (w.attempt_xid,w.tenant_id,w.booking_id,w.snapshot_id)=
          (pg_catalog.pg_current_xact_id_if_assigned(),NEW.tenant_id,NEW.id,NEW.current_snapshot_id);
    IF NOT FOUND THEN
        RAISE check_violation USING MESSAGE='D6B4B exact transaction evidence is missing', CONSTRAINT='d6b4b_precommit';
    END IF;
    RETURN NULL;
END;
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.commit_guard() FROM PUBLIC;
CREATE CONSTRAINT TRIGGER d6b4b_precommit AFTER UPDATE ON migo_booking.booking
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
    WHEN (OLD.state='held' AND NEW.state='confirmed' AND NEW.holder_account_id IS NOT NULL)
    EXECUTE FUNCTION migo_d6b4b_exec.commit_guard();

GRANT EXECUTE ON FUNCTION migo_d6b4b_exec.lookup(text),migo_d6b4b_exec.apply(text,bigint),
    migo_d6b4b_exec.pending_valid(text) TO migo_d6b4b_a,migo_d6b4b_b;
