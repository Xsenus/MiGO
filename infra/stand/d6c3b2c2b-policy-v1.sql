-- Только производная копия одноразового Stand. Существующие witness, authority и cleanup не меняются.
DO $$
BEGIN
    IF current_database()<>'migo_stand' OR current_user<>'migo_owner' OR session_user<>'migo_bootstrap'
       OR current_setting('listen_addresses')<>'' OR inet_server_addr() IS NOT NULL
       OR current_setting('server_version_num')::int/10000<>18 OR current_setting('session_replication_role')<>'origin'
       OR nullif(current_setting('migo.stand_run',true),'') IS NULL
       OR to_regnamespace('migo_d5_bridge') IS NOT NULL
       OR (SELECT count(*) FROM pg_trigger t
           WHERE t.tgrelid=to_regclass('migo_c3b2c1_guard.witness') AND NOT t.tgisinternal)<>2
       OR (SELECT count(*) FROM pg_trigger t WHERE t.tgrelid=to_regclass('migo_c3b2c1_guard.witness')
           AND (t.tgname,t.tgfoid) IN (
             ('c3b2c0a_authority',to_regprocedure('migo_c3b2c2a_late.precommit_authority()')),
             ('c3b2c1_witness_commit',to_regprocedure('migo_c3b2c1_guard.commit_guard()')))
           AND t.tgtype=5 AND t.tgdeferrable AND t.tginitdeferred AND t.tgenabled='O' AND NOT t.tgisinternal
           AND t.tgqual IS NULL AND t.tgnargs=0 AND t.tgattr::text='')<>2
       OR (SELECT count(*) FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
           WHERE c.relnamespace=to_regnamespace('migo_d5_availability')
           AND (c.relname,t.tgtype) IN (('edition',27),('publication',27),('resource_scope',31),('effective_window',31))
           AND t.tgname='d5_immutable' AND t.tgfoid=to_regprocedure('migo_d5_availability.protect_published()')
           AND t.tgenabled='O' AND NOT t.tgdeferrable AND NOT t.tginitdeferred AND NOT t.tgisinternal
           AND t.tgqual IS NULL AND t.tgnargs=0 AND t.tgattr::text='')<>4 THEN
        RAISE check_violation USING MESSAGE='C3B2C2B requires exact isolated D5 and original witness events';
    END IF;
END;
$$;

CREATE SCHEMA migo_c3b2c2b_late;
REVOKE ALL ON SCHEMA migo_c3b2c2b_late FROM PUBLIC;
CREATE TABLE migo_c3b2c2b_late.policy_pin (
    command_xid xid8 PRIMARY KEY,
    tenant uuid NOT NULL,
    venue uuid NOT NULL,
    revision bigint NOT NULL CHECK (revision>0),
    valid_until timestamptz NOT NULL CHECK (isfinite(valid_until)),
    CONSTRAINT c3b2c2b_native_parent FOREIGN KEY (command_xid)
        REFERENCES migo_c3b2c1_guard.witness(command_xid) ON DELETE CASCADE
);
REVOKE ALL ON TABLE migo_c3b2c2b_late.policy_pin FROM PUBLIC;
ALTER TABLE migo_c3b2c2b_late.policy_pin ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c3b2c2b_late.policy_pin FORCE ROW LEVEL SECURITY;

GRANT USAGE ON SCHEMA migo_c3b2c2b_late,migo_c3b2c1_guard,migo_d5_availability,migo_catalog TO migo_c3b2c2b_policy;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope() TO migo_c3b2c2b_policy;
GRANT SELECT (command_xid,tenant,venue) ON migo_c3b2c1_guard.witness TO migo_c3b2c2b_policy;
GRANT SELECT (command_xid,tenant,venue,revision,valid_until) ON migo_c3b2c2b_late.policy_pin TO migo_c3b2c2b_policy;
GRANT SELECT (tenant_id,venue_id,revision) ON migo_d5_availability.publication TO migo_c3b2c2b_policy;
GRANT SELECT (tenant_id,venue_id,revision,zone_name,valid_from,valid_until) ON migo_d5_availability.edition TO migo_c3b2c2b_policy;
GRANT SELECT (tenant_id,id,timezone_name) ON migo_catalog.venue TO migo_c3b2c2b_policy;

CREATE POLICY c3b2c2b_exact ON migo_c3b2c1_guard.witness FOR SELECT TO migo_c3b2c2b_policy
    USING (witness.command_xid=pg_current_xact_id_if_assigned() AND witness.tenant=migo_catalog.tenant_scope());
CREATE POLICY c3b2c2b_exact ON migo_c3b2c2b_late.policy_pin FOR SELECT TO migo_owner,migo_c3b2c2b_policy
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
             AND (policy_pin.command_xid,policy_pin.tenant,policy_pin.venue)=(w.command_xid,w.tenant,w.venue)));
CREATE POLICY c3b2c2b_bootstrap_arm ON migo_c3b2c2b_late.policy_pin FOR INSERT TO migo_owner
    WITH CHECK (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
             AND (policy_pin.command_xid,policy_pin.tenant,policy_pin.venue)=(w.command_xid,w.tenant,w.venue)));
-- Read всех sealed версий exact venue: ни ревизия из pin, ни интервал действия не фильтруют до выбора MAX.
CREATE POLICY c3b2c2b_exact ON migo_d5_availability.publication FOR SELECT TO migo_c3b2c2b_policy
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
             AND (publication.tenant_id,publication.venue_id)=(w.tenant,w.venue)));
CREATE POLICY c3b2c2b_exact ON migo_d5_availability.edition FOR SELECT TO migo_c3b2c2b_policy
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
             AND (edition.tenant_id,edition.venue_id)=(w.tenant,w.venue)));
CREATE POLICY c3b2c2b_exact ON migo_catalog.venue FOR SELECT TO migo_c3b2c2b_policy
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
             AND (venue.tenant_id,venue.id)=(w.tenant,w.venue)));

CREATE FUNCTION migo_c3b2c2b_late.precommit_policy() RETURNS trigger
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    pinned record;
    accepted boolean;
BEGIN
    IF SESSION_USER<>'migo_bootstrap' OR current_setting('transaction_isolation')<>'read committed'
       OR current_setting('session_replication_role')<>'origin'
       OR pg_current_xact_id_if_assigned() IS DISTINCT FROM NEW.command_xid
       OR migo_catalog.tenant_scope() IS DISTINCT FROM NEW.tenant THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2b_policy_scope',MESSAGE='C3B2C2B native operation not visible';
    END IF;
    SELECT p.revision,p.valid_until INTO pinned
    FROM migo_c3b2c2b_late.policy_pin p JOIN migo_c3b2c1_guard.witness w
      ON (p.command_xid,p.tenant,p.venue)=(w.command_xid,w.tenant,w.venue)
    WHERE (w.command_xid,w.tenant,w.venue)=(NEW.command_xid,NEW.tenant,NEW.venue);
    IF NOT FOUND THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2b_policy_missing',MESSAGE='C3B2C2B same-XID policy pin required';
    END IF;
    -- Как D5 StillCurrent: сначала latest sealed, потом exact scope/zone и clock; не читаем occupancy.
    WITH latest AS MATERIALIZED (
      SELECT p.revision FROM migo_d5_availability.publication p
      WHERE (p.tenant_id,p.venue_id)=(NEW.tenant,NEW.venue) ORDER BY p.revision DESC LIMIT 1
    ), observed AS MATERIALIZED (SELECT clock_timestamp() AS t)
    SELECT EXISTS (
      SELECT FROM latest l JOIN migo_d5_availability.edition e
         ON (e.tenant_id,e.venue_id,e.revision)=(NEW.tenant,NEW.venue,l.revision)
      JOIN migo_catalog.venue v ON (v.tenant_id,v.id,v.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
      CROSS JOIN observed n
      WHERE e.revision=pinned.revision AND e.valid_until=pinned.valid_until
        AND e.valid_from<=n.t AND n.t<e.valid_until
    ) INTO accepted;
    IF accepted IS NOT TRUE THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2b_policy_denied',MESSAGE='C3B2C2B pinned latest D5 edition not current';
    END IF;
    RETURN NULL;
END;
$$;
REVOKE ALL ON FUNCTION migo_c3b2c2b_late.precommit_policy() FROM PUBLIC;
-- Нельзя пропустить callback, пропустив только companion: событие рождается на исходном witness.
CREATE CONSTRAINT TRIGGER c3b2c0b_policy AFTER INSERT ON migo_c3b2c1_guard.witness
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION migo_c3b2c2b_late.precommit_policy();
