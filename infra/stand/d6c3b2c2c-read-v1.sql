-- Только disposable C2C1 после exact C1/C2A/C2B. Нет entrypoint, собственного DML или новых grants прежним ролям.
DO $$
BEGIN
    IF current_database()<>'migo_stand' OR current_user<>'migo_owner' OR session_user<>'migo_bootstrap'
       OR current_setting('listen_addresses')<>'' OR inet_server_addr() IS NOT NULL
       OR current_setting('server_version_num')::int/10000<>18 OR current_setting('session_replication_role')<>'origin'
       OR nullif(current_setting('migo.stand_run',true),'') IS NULL
       OR to_regnamespace('migo_d5_bridge') IS NOT NULL
       OR NOT EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid=to_regclass('migo_c3b2c1_guard.witness')
            AND t.tgname='c3b2c0b_policy' AND t.tgfoid=to_regprocedure('migo_c3b2c2b_late.precommit_policy()')
            AND t.tgtype=5 AND t.tgdeferrable AND t.tginitdeferred AND t.tgenabled='O' AND NOT t.tgisinternal) THEN
        RAISE check_violation USING MESSAGE='C3B2C2C requires isolated deferred policy witness';
    END IF;
END;
$$;
GRANT USAGE ON SCHEMA migo_c3b2c1_guard,migo_catalog,migo_d5_availability TO migo_c2c_policy_read;
GRANT USAGE ON SCHEMA migo_c3b2c1_guard,migo_catalog,migo_booking TO migo_c2c_occupancy_read;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope() TO migo_c2c_policy_read,migo_c2c_occupancy_read;
GRANT SELECT (command_xid,tenant,venue,resources) ON migo_c3b2c1_guard.witness TO migo_c2c_policy_read;
GRANT SELECT (command_xid,tenant,resources,game,pads) ON migo_c3b2c1_guard.witness TO migo_c2c_occupancy_read;
GRANT SELECT (tenant_id,id,timezone_name) ON migo_catalog.venue TO migo_c2c_policy_read;
GRANT SELECT (tenant_id,venue_id,revision) ON migo_d5_availability.publication TO migo_c2c_policy_read;
GRANT SELECT (tenant_id,venue_id,revision,zone_name,horizon,valid_from,valid_until) ON migo_d5_availability.edition TO migo_c2c_policy_read;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,open_count,break_count,closed_count) ON migo_d5_availability.resource_scope TO migo_c2c_policy_read;
GRANT SELECT (tenant_id,venue_id,revision,resource_id,kind,ordinal,span) ON migo_d5_availability.effective_window TO migo_c2c_policy_read;
GRANT SELECT (tenant_id,resource_id,during,state) ON migo_booking.allocation TO migo_c2c_occupancy_read;

CREATE POLICY c2c_live_xid ON migo_c3b2c1_guard.witness FOR SELECT TO migo_c2c_policy_read,migo_c2c_occupancy_read
    USING (witness.command_xid=pg_current_xact_id_if_assigned() AND witness.tenant=migo_catalog.tenant_scope());
CREATE POLICY c2c_policy_exact ON migo_catalog.venue FOR SELECT TO migo_c2c_policy_read
    USING (EXISTS(SELECT FROM migo_c3b2c1_guard.witness w
        WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (venue.tenant_id,venue.id)=(w.tenant,w.venue)));
CREATE POLICY c2c_policy_exact ON migo_d5_availability.publication FOR SELECT TO migo_c2c_policy_read
    USING (EXISTS(SELECT FROM migo_c3b2c1_guard.witness w
        WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (publication.tenant_id,publication.venue_id)=(w.tenant,w.venue)));
CREATE POLICY c2c_policy_exact ON migo_d5_availability.edition FOR SELECT TO migo_c2c_policy_read
    USING (EXISTS(SELECT FROM migo_c3b2c1_guard.witness w
        WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (edition.tenant_id,edition.venue_id)=(w.tenant,w.venue)));
CREATE POLICY c2c_policy_exact ON migo_d5_availability.resource_scope FOR SELECT TO migo_c2c_policy_read
    USING (EXISTS(SELECT FROM migo_c3b2c1_guard.witness w
        WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (resource_scope.tenant_id,resource_scope.venue_id)=(w.tenant,w.venue)
          AND resource_scope.resource_id=ANY(w.resources)));
CREATE POLICY c2c_policy_exact ON migo_d5_availability.effective_window FOR SELECT TO migo_c2c_policy_read
    USING (EXISTS(SELECT FROM migo_c3b2c1_guard.witness w
        WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (effective_window.tenant_id,effective_window.venue_id)=(w.tenant,w.venue)
          AND effective_window.resource_id=ANY(w.resources)));

-- У ресурса только одно padded окно из immutable witness. Venue/booking/snapshot/holder не читаются,
-- опубликованные окна и права writer недоступны. Tenant-wide встречные строки не зависят от площадки.
CREATE POLICY c2c_occupancy_exact ON migo_booking.allocation FOR SELECT TO migo_c2c_occupancy_read
    USING (state IN ('held','confirmed') AND EXISTS (
        SELECT FROM migo_c3b2c1_guard.witness w CROSS JOIN generate_series(1,2) i(n)
        WHERE w.command_xid=pg_current_xact_id_if_assigned()
          AND (allocation.tenant_id,allocation.resource_id)=(w.tenant,w.resources[i.n])
          AND allocation.during && tstzrange(lower(w.game)-make_interval(secs=>w.pads[2*i.n-1]),
                                             upper(w.game)+make_interval(secs=>w.pads[2*i.n]),'[)')));
