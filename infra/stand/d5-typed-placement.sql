-- Stand D5 only. D6 keeps the original read_occupancy contract and grants.
GRANT SELECT (kind) ON migo_catalog.resource_venue TO migo_d5_reader_guard;

CREATE FUNCTION migo_d5_bridge.matches_placement(
    p_court uuid, p_coach uuid, p_admission uuid, p_permission uuid, p_session uuid)
RETURNS boolean
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
    WITH scope AS MATERIALIZED (
        SELECT migo_catalog.tenant_scope() AS tenant,
               migo_session_store.scope_uuid('migo.d4_venue_id') AS venue,
               migo_session_store.scope_uuid('migo.session_subject_id') AS subject,
               pg_catalog.clock_timestamp() AS observed
    )
    SELECT EXISTS (
        SELECT FROM scope x
        JOIN migo_session_store.verified_session s
          ON (s.tenant_id,s.account_id,s.admission_id,s.session_id)=(x.tenant,x.subject,p_admission,p_session)
        JOIN migo_session_store.membership_admission m
          ON (m.tenant_id,m.account_id,m.admission_id)=(s.tenant_id,s.account_id,s.admission_id)
        JOIN migo_d4_confirm.venue_permission p
          ON (p.tenant_id,p.venue_id,p.principal_id,p.admission_id,p.permission_id)=
             (x.tenant,x.venue,x.subject,p_admission,p_permission)
        JOIN migo_catalog.resource_venue court
          ON (court.tenant_id,court.venue_id,court.resource_id)=(x.tenant,x.venue,p_court)
        WHERE SESSION_USER='migo_d4_writer'
          AND s.revoked_at IS NULL AND m.revoked_at IS NULL AND p.revoked_at IS NULL
          AND m.admitted_at<=s.starts_at AND s.starts_at<=x.observed AND x.observed<s.expires_at
          AND court.kind='court'
          AND (p_coach IS NULL OR (p_coach<>p_court AND EXISTS (
              SELECT FROM migo_catalog.resource_venue coach
              WHERE (coach.tenant_id,coach.venue_id,coach.resource_id)=(x.tenant,x.venue,p_coach)
                AND coach.kind='coach'
          )))
    );
$$;
REVOKE ALL ON FUNCTION migo_d5_bridge.matches_placement(uuid,uuid,uuid,uuid,uuid) FROM PUBLIC;
