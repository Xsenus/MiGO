-- Только изолированная D5 проба; D4 actor — доверенная серверная идентичность, не внешний SQL LOGIN.
GRANT USAGE ON SCHEMA migo_d5_availability TO migo_d4_writer,migo_d5_reader_guard;
GRANT USAGE ON SCHEMA migo_catalog,migo_booking,migo_d4_confirm,migo_session_store TO migo_d5_reader_guard;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_d5_reader_guard;

CREATE POLICY d5_scope ON migo_d5_availability.edition FOR SELECT TO migo_d4_writer,migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d5_scope ON migo_d5_availability.publication FOR SELECT TO migo_d4_writer,migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d5_scope ON migo_d5_availability.resource_scope FOR SELECT TO migo_d4_writer,migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d5_scope ON migo_d5_availability.effective_window FOR SELECT TO migo_d4_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d5_scope ON migo_catalog.venue FOR SELECT TO migo_d4_writer,migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d5_placement ON migo_catalog.resource_venue FOR SELECT TO migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id'));
CREATE POLICY d5_permission ON migo_d4_confirm.venue_permission FOR SELECT TO migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND venue_id=migo_session_store.scope_uuid('migo.d4_venue_id')
           AND principal_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d5_live_session ON migo_session_store.verified_session FOR SELECT TO migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d5_live_admission ON migo_session_store.membership_admission FOR SELECT TO migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d5_reader_guard;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d5_reader_guard;
-- Только узкий definer читает occupancy общего ресурса без фильтра venue. У D4 writer нет нового права на booking IDs.
CREATE POLICY d5_only_busy ON migo_booking.allocation FOR SELECT TO migo_d5_reader_guard
    USING (tenant_id=migo_catalog.tenant_scope());

GRANT SELECT (tenant_id,venue_id,revision,zone_name,horizon,valid_from,valid_until)
    ON migo_d5_availability.edition TO migo_d4_writer,migo_d5_reader_guard;
GRANT SELECT (tenant_id,venue_id,revision) ON migo_d5_availability.publication TO migo_d4_writer,migo_d5_reader_guard;
GRANT SELECT (tenant_id,venue_id,revision,resource_id) ON migo_d5_availability.resource_scope TO migo_d4_writer,migo_d5_reader_guard;
GRANT SELECT (open_count,break_count,closed_count) ON migo_d5_availability.resource_scope TO migo_d4_writer;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,kind,ordinal,span) ON migo_d5_availability.effective_window TO migo_d4_writer;
GRANT SELECT (tenant_id,id,timezone_name) ON migo_catalog.venue TO migo_d4_writer,migo_d5_reader_guard;
GRANT SELECT (tenant_id,venue_id,resource_id) ON migo_catalog.resource_venue TO migo_d5_reader_guard;
GRANT SELECT (tenant_id,venue_id,principal_id,admission_id,permission_id,revoked_at)
    ON migo_d4_confirm.venue_permission TO migo_d5_reader_guard;
GRANT SELECT (tenant_id,venue_id,resource_id,during,state) ON migo_booking.allocation TO migo_d5_reader_guard;

CREATE SCHEMA migo_d5_bridge;
REVOKE ALL ON SCHEMA migo_d5_bridge FROM PUBLIC;
CREATE FUNCTION migo_d5_bridge.read_occupancy(p_resource uuid,p_window tstzrange,p_take integer,p_revision bigint,
    p_admission uuid,p_permission uuid,p_session uuid)
RETURNS TABLE(venue_id uuid,starts_at timestamptz,ends_at timestamptz,state text)
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    t uuid := migo_catalog.tenant_scope();
    v uuid := migo_session_store.scope_uuid('migo.d4_venue_id');
    subject uuid := migo_session_store.scope_uuid('migo.session_subject_id');
    observed timestamptz := pg_catalog.clock_timestamp();
BEGIN
    -- Вход от D4 после re-auth в том же lease. GUC без исходного fixture LOGIN и сохранённого grant недостаточен.
    IF SESSION_USER <> 'migo_d4_writer' OR t IS NULL OR v IS NULL OR subject IS NULL
       OR p_resource IS NULL OR p_revision IS NULL OR p_admission IS NULL OR p_permission IS NULL OR p_session IS NULL
       OR p_window IS NULL OR pg_catalog.isempty(p_window)
       OR NOT pg_catalog.lower_inc(p_window) OR pg_catalog.upper_inc(p_window)
       OR pg_catalog.lower_inf(p_window) OR pg_catalog.upper_inf(p_window)
       OR NOT pg_catalog.isfinite(pg_catalog.lower(p_window)) OR NOT pg_catalog.isfinite(pg_catalog.upper(p_window))
       OR p_take IS NULL OR p_take NOT BETWEEN 1 AND 257
       OR NOT EXISTS (SELECT FROM migo_d4_confirm.venue_permission p
             WHERE (p.tenant_id,p.venue_id,p.principal_id,p.admission_id,p.permission_id)=(t,v,subject,p_admission,p_permission)
               AND p.revoked_at IS NULL)
       OR NOT EXISTS (
            SELECT FROM migo_session_store.verified_session s
            JOIN migo_session_store.membership_admission m USING (tenant_id,account_id,admission_id)
            WHERE (s.tenant_id,s.account_id,s.admission_id,s.session_id)=(t,subject,p_admission,p_session)
              AND s.revoked_at IS NULL AND m.revoked_at IS NULL AND m.admitted_at<=s.starts_at
              AND s.starts_at<=observed AND observed<s.expires_at)
       OR NOT EXISTS (SELECT FROM migo_catalog.resource_venue r WHERE (r.tenant_id,r.venue_id,r.resource_id)=(t,v,p_resource))
       OR NOT EXISTS (SELECT FROM migo_d5_availability.edition e
            JOIN migo_catalog.venue z ON (z.tenant_id,z.id,z.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
            JOIN migo_d5_availability.resource_scope s ON (s.tenant_id,s.venue_id,s.revision,s.resource_id)=
                 (e.tenant_id,e.venue_id,e.revision,p_resource)
            WHERE (e.tenant_id,e.venue_id,e.revision)=(t,v,p_revision)
                 AND e.revision=(SELECT max(x.revision) FROM migo_d5_availability.publication x WHERE (x.tenant_id,x.venue_id)=(t,v))
                 AND e.valid_from<=observed AND observed<e.valid_until AND e.horizon @> p_window) THEN
        RAISE insufficient_privilege USING MESSAGE='D5 scoped occupancy is not available';
    END IF;
    RETURN QUERY SELECT a.venue_id,
        greatest(pg_catalog.lower(a.during),pg_catalog.lower(p_window)),
        least(pg_catalog.upper(a.during),pg_catalog.upper(p_window)),a.state
      FROM migo_booking.allocation a
      WHERE a.tenant_id=t AND a.resource_id=p_resource AND a.during && p_window
        AND a.state IN ('held','confirmed')
      ORDER BY pg_catalog.lower(a.during),pg_catalog.upper(a.during),a.venue_id
      LIMIT p_take;
END;
$$;
REVOKE ALL ON FUNCTION migo_d5_bridge.read_occupancy(uuid,tstzrange,integer,bigint,uuid,uuid,uuid) FROM PUBLIC;
