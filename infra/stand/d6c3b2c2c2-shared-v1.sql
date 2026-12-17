-- Новый disposable C2C2 профиль. Нет C1 witness, native release, bridge или runtime grant.
DO $$
BEGIN
    IF current_database()<>'migo_stand' OR current_user<>'migo_owner' OR session_user<>'migo_bootstrap'
       OR current_setting('listen_addresses')<>'' OR inet_server_addr() IS NOT NULL
       OR current_setting('server_version_num')::int/10000<>18 OR current_setting('session_replication_role')<>'origin'
       OR nullif(current_setting('migo.stand_run',true),'') IS NULL
       OR to_regnamespace('migo_c3b2c1_guard') IS NOT NULL OR to_regnamespace('migo_d5_bridge') IS NOT NULL
       OR to_regnamespace('migo_hold_history') IS NOT NULL OR to_regclass('migo_d5_availability.publication') IS NULL THEN
        RAISE check_violation USING MESSAGE='C2C2 requires its separate isolated D3 and sealed D5';
    END IF;
END;
$$;

CREATE SCHEMA migo_c2c2_read_scope;
REVOKE ALL ON SCHEMA migo_c2c2_read_scope FROM PUBLIC;
CREATE TABLE migo_c2c2_read_scope.demand (
    command_xid xid8 PRIMARY KEY,
    tenant uuid NOT NULL,
    venue uuid NOT NULL,
    court uuid NOT NULL,
    coach uuid NOT NULL CHECK (coach<>court),
    court_window tstzrange NOT NULL CHECK (NOT isempty(court_window) AND lower_inc(court_window) AND NOT upper_inc(court_window)
        AND NOT lower_inf(court_window) AND NOT upper_inf(court_window) AND isfinite(lower(court_window)) AND isfinite(upper(court_window))),
    coach_window tstzrange NOT NULL CHECK (NOT isempty(coach_window) AND lower_inc(coach_window) AND NOT upper_inc(coach_window)
        AND NOT lower_inf(coach_window) AND NOT upper_inf(coach_window) AND isfinite(lower(coach_window)) AND isfinite(upper(coach_window))),
    revision bigint NOT NULL CHECK (revision>0),
    FOREIGN KEY (tenant,venue,court) REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    FOREIGN KEY (tenant,venue,coach) REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    FOREIGN KEY (tenant,venue,revision) REFERENCES migo_d5_availability.publication(tenant_id,venue_id,revision)
);
REVOKE ALL ON TABLE migo_c2c2_read_scope.demand FROM PUBLIC;
ALTER TABLE migo_c2c2_read_scope.demand ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c2c2_read_scope.demand FORCE ROW LEVEL SECURITY;
CREATE POLICY c2c2_owner_arm ON migo_c2c2_read_scope.demand FOR INSERT TO migo_owner
    WITH CHECK (demand.command_xid=pg_current_xact_id_if_assigned() AND demand.tenant=migo_catalog.tenant_scope()
      AND EXISTS (SELECT FROM migo_catalog.resource_venue r
                  WHERE (r.tenant_id,r.venue_id,r.resource_id,r.kind)=(demand.tenant,demand.venue,demand.court,'court'))
      AND EXISTS (SELECT FROM migo_catalog.resource_venue r
                  WHERE (r.tenant_id,r.venue_id,r.resource_id,r.kind)=(demand.tenant,demand.venue,demand.coach,'coach')));
CREATE POLICY c2c2_native_xid ON migo_c2c2_read_scope.demand FOR SELECT TO migo_owner,migo_c2c2_policy_read,migo_c2c2_occupancy_read
    USING (demand.command_xid=pg_current_xact_id_if_assigned() AND demand.tenant=migo_catalog.tenant_scope());

GRANT USAGE ON SCHEMA migo_c2c2_read_scope,migo_catalog,migo_d5_availability TO migo_c2c2_policy_read;
GRANT USAGE ON SCHEMA migo_c2c2_read_scope,migo_catalog,migo_booking TO migo_c2c2_occupancy_read;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope() TO migo_c2c2_policy_read,migo_c2c2_occupancy_read;
GRANT SELECT (command_xid,tenant,venue,court,coach) ON migo_c2c2_read_scope.demand TO migo_c2c2_policy_read;
GRANT SELECT (command_xid,tenant,court,coach,court_window,coach_window) ON migo_c2c2_read_scope.demand TO migo_c2c2_occupancy_read;
GRANT SELECT (tenant_id,id,timezone_name) ON migo_catalog.venue TO migo_c2c2_policy_read;
GRANT SELECT (tenant_id,venue_id,revision) ON migo_d5_availability.publication TO migo_c2c2_policy_read;
GRANT SELECT (tenant_id,venue_id,revision,zone_name,horizon,valid_from,valid_until) ON migo_d5_availability.edition TO migo_c2c2_policy_read;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,open_count,break_count,closed_count) ON migo_d5_availability.resource_scope TO migo_c2c2_policy_read;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,kind,ordinal,span) ON migo_d5_availability.effective_window TO migo_c2c2_policy_read;
GRANT SELECT (tenant_id,resource_id,during,state) ON migo_booking.allocation TO migo_c2c2_occupancy_read;

CREATE POLICY c2c2_policy_exact ON migo_catalog.venue FOR SELECT TO migo_c2c2_policy_read
    USING (EXISTS(SELECT FROM migo_c2c2_read_scope.demand d WHERE d.command_xid=pg_current_xact_id_if_assigned()
        AND (venue.tenant_id,venue.id)=(d.tenant,d.venue)));
CREATE POLICY c2c2_policy_exact ON migo_d5_availability.publication FOR SELECT TO migo_c2c2_policy_read
    USING (EXISTS(SELECT FROM migo_c2c2_read_scope.demand d WHERE d.command_xid=pg_current_xact_id_if_assigned()
        AND (publication.tenant_id,publication.venue_id)=(d.tenant,d.venue)));
CREATE POLICY c2c2_policy_exact ON migo_d5_availability.edition FOR SELECT TO migo_c2c2_policy_read
    USING (EXISTS(SELECT FROM migo_c2c2_read_scope.demand d WHERE d.command_xid=pg_current_xact_id_if_assigned()
        AND (edition.tenant_id,edition.venue_id)=(d.tenant,d.venue)));
CREATE POLICY c2c2_policy_exact ON migo_d5_availability.resource_scope FOR SELECT TO migo_c2c2_policy_read
    USING (EXISTS(SELECT FROM migo_c2c2_read_scope.demand d WHERE d.command_xid=pg_current_xact_id_if_assigned()
        AND (resource_scope.tenant_id,resource_scope.venue_id)=(d.tenant,d.venue)
        AND resource_scope.resource_id IN (d.court,d.coach)));
CREATE POLICY c2c2_policy_exact ON migo_d5_availability.effective_window FOR SELECT TO migo_c2c2_policy_read
    USING (EXISTS(SELECT FROM migo_c2c2_read_scope.demand d WHERE d.command_xid=pg_current_xact_id_if_assigned()
        AND (effective_window.tenant_id,effective_window.venue_id)=(d.tenant,d.venue)
        AND effective_window.resource_id IN (d.court,d.coach)));

-- Exact ресурсы/диапазоны единственного demand; нет фильтра venue или доступа к venue_id/book в этой роли.
CREATE POLICY c2c2_occupancy_exact ON migo_booking.allocation FOR SELECT TO migo_c2c2_occupancy_read
    USING (allocation.state IN ('held','confirmed') AND EXISTS(
      SELECT FROM migo_c2c2_read_scope.demand d WHERE d.command_xid=pg_current_xact_id_if_assigned()
        AND allocation.tenant_id=d.tenant
        AND ((allocation.resource_id=d.court AND allocation.during && d.court_window)
          OR (allocation.resource_id=d.coach AND allocation.during && d.coach_window))));
