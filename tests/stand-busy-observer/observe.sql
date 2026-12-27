-- Only in the Windows fixture's own ephemeral cluster, before enabling any test LOGIN.
CREATE SCHEMA migo_busy;
REVOKE ALL ON SCHEMA migo_busy FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_busy,migo_session_store,migo_c1_read,migo_d2_scope,migo_d6b2_fixture,
    migo_catalog,migo_booking,migo_d5_availability TO migo_busy_guard;

-- Each physical login fixes a single route, D1 session and demand. No request parameters or LOCAL authority.
CREATE FUNCTION migo_busy.tenant() RETURNS uuid
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE WHEN session_user IN ('migo_busy_a1','migo_busy_a2','migo_busy_short')
                THEN '10000000-0000-0000-0000-000000000001'::uuid
                WHEN session_user='migo_busy_b' THEN '10000000-0000-0000-0000-000000000002'::uuid END
$$;
CREATE FUNCTION migo_busy.venue() RETURNS uuid
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE WHEN session_user='migo_busy_a2' THEN '20000000-0000-0000-0000-000000000002'::uuid
                WHEN migo_busy.tenant() IS NOT NULL THEN '20000000-0000-0000-0000-000000000001'::uuid END
$$;
CREATE FUNCTION migo_busy.court() RETURNS uuid
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE WHEN session_user='migo_busy_a2' THEN '30000000-0000-0000-0000-000000000002'::uuid
                WHEN migo_busy.tenant() IS NOT NULL THEN '30000000-0000-0000-0000-000000000001'::uuid END
$$;

GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_busy_guard;
CREATE POLICY busy_read ON migo_session_store.membership_admission FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND account_id='30000000-0000-0000-0000-000000000006'::uuid);
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_busy_guard;
CREATE POLICY busy_read ON migo_session_store.verified_session FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND account_id='30000000-0000-0000-0000-000000000006'::uuid);
GRANT SELECT (tenant_id,account_id,admission_id,venue_id)
    ON migo_d2_scope.venue_admission TO migo_busy_guard;
CREATE POLICY busy_read ON migo_d2_scope.venue_admission FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND account_id='30000000-0000-0000-0000-000000000006'::uuid AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,enabled)
    ON migo_c1_read.tenant_state TO migo_busy_guard;
CREATE POLICY busy_read ON migo_c1_read.tenant_state FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant());
GRANT SELECT (tenant_id,venue_id,account_id,active)
    ON migo_c1_read.venue_grant TO migo_busy_guard;
CREATE POLICY busy_read ON migo_c1_read.venue_grant FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND account_id='30000000-0000-0000-0000-000000000006'::uuid AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,venue_id)
    ON migo_c1_read.venue_calendar_projection TO migo_busy_guard;
CREATE POLICY busy_read ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,venue_id,account_id,admission_id)
    ON migo_d6b2_fixture.permit TO migo_busy_guard;
CREATE POLICY busy_read ON migo_d6b2_fixture.permit FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND account_id='30000000-0000-0000-0000-000000000006'::uuid AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,id,timezone_name)
    ON migo_catalog.venue TO migo_busy_guard;
CREATE POLICY busy_read ON migo_catalog.venue FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND id=migo_busy.venue());
GRANT SELECT (tenant_id,venue_id,resource_id,kind)
    ON migo_catalog.resource_venue TO migo_busy_guard;
CREATE POLICY busy_read ON migo_catalog.resource_venue FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue() AND resource_id IN (migo_busy.court(),'30000000-0000-0000-0000-000000000003'::uuid));
GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at,holder_venue_id)
    ON migo_booking.booking TO migo_busy_guard;
CREATE POLICY busy_read ON migo_booking.booking FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND holder_venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,booking_id,id,venue_id,coach_required,game)
    ON migo_booking.booking_snapshot TO migo_busy_guard;
CREATE POLICY busy_read ON migo_booking.booking_snapshot FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds,during)
    ON migo_booking.snapshot_requirement TO migo_busy_guard;
CREATE POLICY busy_read ON migo_booking.snapshot_requirement FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,booking_id,snapshot_id,requirement_id,venue_id,kind,resource_id,during,state)
    ON migo_booking.allocation TO migo_busy_guard;
CREATE POLICY busy_read ON migo_booking.allocation FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue() AND resource_id IN (migo_busy.court(),'30000000-0000-0000-0000-000000000003'::uuid));
GRANT SELECT (tenant_id,venue_id,revision)
    ON migo_d5_availability.publication TO migo_busy_guard;
CREATE POLICY busy_read ON migo_d5_availability.publication FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,venue_id,revision,zone_name,valid_from,valid_until,horizon)
    ON migo_d5_availability.edition TO migo_busy_guard;
CREATE POLICY busy_read ON migo_d5_availability.edition FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue());
GRANT SELECT (tenant_id,venue_id,revision,resource_id,open_count,break_count,closed_count)
    ON migo_d5_availability.resource_scope TO migo_busy_guard;
CREATE POLICY busy_read ON migo_d5_availability.resource_scope FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue() AND resource_id=migo_busy.court());
GRANT SELECT (tenant_id,venue_id,revision,resource_id,kind,ordinal,span)
    ON migo_d5_availability.effective_window TO migo_busy_guard;
CREATE POLICY busy_read ON migo_d5_availability.effective_window FOR SELECT TO migo_busy_guard
    USING (tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue() AND resource_id=migo_busy.court());

CREATE FUNCTION migo_busy.admitted(at_time timestamptz) RETURNS boolean
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (
        SELECT FROM migo_session_store.verified_session s
        JOIN migo_session_store.membership_admission m USING (tenant_id,account_id,admission_id)
        JOIN migo_d2_scope.venue_admission a USING (tenant_id,account_id,admission_id)
        JOIN migo_c1_read.tenant_state t USING (tenant_id)
        JOIN migo_c1_read.venue_grant g USING (tenant_id,account_id,venue_id)
        JOIN migo_c1_read.venue_calendar_projection p USING (tenant_id,venue_id)
        JOIN migo_d6b2_fixture.permit h USING (tenant_id,account_id,admission_id,venue_id)
        WHERE s.tenant_id=migo_busy.tenant() AND a.venue_id=migo_busy.venue() AND t.enabled AND g.active
          AND s.account_id='30000000-0000-0000-0000-000000000006'
          AND s.admission_id='70000000-0000-0000-0000-000000000006'
          AND s.session_id=CASE session_user
              WHEN 'migo_busy_b' THEN '50000000-0000-0000-0000-000000000016'::uuid
              WHEN 'migo_busy_short' THEN '50000000-0000-0000-0000-000000000071'::uuid
              ELSE '50000000-0000-0000-0000-000000000006'::uuid END
          AND m.revoked_at IS NULL AND s.revoked_at IS NULL AND m.admitted_at<=s.starts_at
          AND s.starts_at<=at_time AND at_time<s.expires_at
          AND EXISTS (SELECT FROM migo_catalog.resource_venue v
                      WHERE v.resource_id=migo_busy.court() AND v.kind='court')
          AND EXISTS (SELECT FROM migo_catalog.resource_venue v
                      WHERE v.resource_id='30000000-0000-0000-0000-000000000003' AND v.kind='coach'))
$$;

-- Select the publication first. Validate all declared groups, including missing rows and the 257th window.
CREATE FUNCTION migo_busy.edition(at_time timestamptz, padded tstzrange) RETURNS bigint
LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    WITH latest AS MATERIALIZED (
        SELECT revision FROM migo_d5_availability.publication
        WHERE tenant_id=migo_busy.tenant() AND venue_id=migo_busy.venue() ORDER BY revision DESC LIMIT 1
    ), scope AS MATERIALIZED (
        SELECT e.revision,e.horizon,r.open_count,r.break_count,r.closed_count
        FROM latest l JOIN migo_d5_availability.edition e USING (revision)
        JOIN migo_catalog.venue v ON (v.tenant_id,v.id,v.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
        JOIN migo_d5_availability.resource_scope r USING (revision)
        WHERE (e.tenant_id,e.venue_id)=(migo_busy.tenant(),migo_busy.venue())
          AND (r.tenant_id,r.venue_id,r.resource_id)=(e.tenant_id,e.venue_id,migo_busy.court())
          AND e.valid_from<=at_time AND at_time<e.valid_until AND e.horizon @> padded
    ), windows AS MATERIALIZED (
        SELECT w.kind,w.ordinal,w.span FROM scope s JOIN migo_d5_availability.effective_window w USING (revision)
        WHERE (w.tenant_id,w.venue_id,w.resource_id)=(migo_busy.tenant(),migo_busy.venue(),migo_busy.court())
        ORDER BY w.kind,w.ordinal LIMIT 257
    )
    SELECT s.revision FROM scope s WHERE (
        SELECT count(*)<=256 AND bool_and(s.horizon @> span)
          AND count(*) FILTER (WHERE kind=1)=s.open_count
          AND count(*) FILTER (WHERE kind=2)=s.break_count
          AND count(*) FILTER (WHERE kind=3)=s.closed_count
          -- PK guarantees uniqueness and ordinal >= 1. Count plus max proves no gaps.
          AND bool_and(ordinal <= (ARRAY[s.open_count,s.break_count,s.closed_count])[kind])
          AND (range_agg(span) FILTER (WHERE kind=1)) @> padded
          AND NOT bool_or(kind IN (2,3) AND span && padded)
        FROM windows)
$$;

-- Only the same complete, active graph can prove occupancy. D3 keys and GiST rule out a second active
-- intersecting allocation and the deferred graph FKs are checked on the committed fixture.
CREATE FUNCTION migo_busy.pair(at_time timestamptz, game_window tstzrange, padded tstzrange, coached tstzrange)
RETURNS boolean LANGUAGE sql STABLE SET search_path=pg_catalog,pg_temp AS $$
    SELECT count(*)=1 FROM migo_booking.allocation c
    JOIN migo_booking.booking b ON (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)=
                                 (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
    JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id,s.venue_id)=
                                 (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
    JOIN migo_booking.allocation h ON (h.tenant_id,h.booking_id,h.snapshot_id,h.venue_id)=
                                 (c.tenant_id,c.booking_id,c.snapshot_id,c.venue_id)
    JOIN migo_booking.snapshot_requirement rc ON (rc.tenant_id,rc.booking_id,rc.snapshot_id,rc.id)=
                                 (c.tenant_id,c.booking_id,c.snapshot_id,c.requirement_id)
    JOIN migo_booking.snapshot_requirement rh ON (rh.tenant_id,rh.booking_id,rh.snapshot_id,rh.id)=
                                 (h.tenant_id,h.booking_id,h.snapshot_id,h.requirement_id)
    WHERE c.tenant_id=migo_busy.tenant() AND c.venue_id=migo_busy.venue()
      AND b.state='held' AND at_time<b.expires_at AND s.coach_required AND s.game=game_window
      AND (c.kind,c.resource_id,c.during,c.state)=('court',migo_busy.court(),padded,'held')
      AND (h.kind,h.resource_id,h.during,h.state)=('coach','30000000-0000-0000-0000-000000000003'::uuid,coached,'held')
      AND (rc.venue_id,rc.kind,rc.game,rc.buffer_before_seconds,rc.buffer_after_seconds,rc.during)=
          (c.venue_id,c.kind,game_window,60,120,padded)
      AND (rh.venue_id,rh.kind,rh.game,rh.buffer_before_seconds,rh.buffer_after_seconds,rh.during)=
          (h.venue_id,h.kind,game_window,180,240,coached)
$$;

CREATE FUNCTION migo_busy.observe() RETURNS text
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET lock_timeout='3500ms' AS $$
DECLARE
    t constant uuid := migo_busy.tenant();
    game_window constant tstzrange := '[2044-01-15 08:00:00.000123+00,2044-01-15 09:00:00.000123+00)';
    padded constant tstzrange := tstzrange(lower(game_window)-interval '60 seconds',upper(game_window)+interval '120 seconds','[)');
    coached constant tstzrange := tstzrange(lower(game_window)-interval '180 seconds',upper(game_window)+interval '240 seconds','[)');
    revision bigint;
    occupied boolean;
BEGIN
    IF current_setting('transaction_read_only')<>'on' OR current_setting('transaction_isolation')<>'read committed'
       OR t IS NULL OR pg_current_xact_id_if_assigned() IS NOT NULL OR NOT migo_busy.admitted(clock_timestamp()) THEN
        RETURN 'Unavailable';
    END IF;
    PERFORM pg_advisory_xact_lock(184161052,hashtext(t::text));
    IF NOT migo_busy.admitted(clock_timestamp()) THEN RETURN 'Unavailable'; END IF;
    revision := migo_busy.edition(clock_timestamp(),padded);
    IF revision IS NULL THEN RETURN 'Unavailable'; END IF;

    -- Load the graph before the final clock sample, so even a relation wait cannot preserve an old TTL.
    IF NOT migo_busy.pair(clock_timestamp(),game_window,padded,coached) THEN RETURN 'Unavailable'; END IF;
    WITH moment AS MATERIALIZED (SELECT clock_timestamp() AS observed)
    SELECT CASE WHEN migo_busy.admitted(observed) AND migo_busy.edition(observed,padded)=revision
                THEN migo_busy.pair(observed,game_window,padded,coached) ELSE false END
    INTO occupied FROM moment;
    RETURN CASE WHEN occupied AND pg_current_xact_id_if_assigned() IS NULL THEN 'Busy' ELSE 'Unavailable' END;
END;
$$;

REVOKE ALL ON ALL FUNCTIONS IN SCHEMA migo_busy FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_busy TO migo_busy_a1,migo_busy_a2,migo_busy_b,migo_busy_short;
GRANT EXECUTE ON FUNCTION migo_busy.observe() TO migo_busy_a1,migo_busy_a2,migo_busy_b,migo_busy_short;
RESET ROLE;
ALTER FUNCTION migo_busy.tenant() OWNER TO migo_busy_guard;
ALTER FUNCTION migo_busy.venue() OWNER TO migo_busy_guard;
ALTER FUNCTION migo_busy.court() OWNER TO migo_busy_guard;
ALTER FUNCTION migo_busy.admitted(timestamptz) OWNER TO migo_busy_guard;
ALTER FUNCTION migo_busy.edition(timestamptz,tstzrange) OWNER TO migo_busy_guard;
ALTER FUNCTION migo_busy.pair(timestamptz,tstzrange,tstzrange,tstzrange) OWNER TO migo_busy_guard;
ALTER FUNCTION migo_busy.observe() OWNER TO migo_busy_guard;
