-- Private LocalClub only. Keep complete versions for historical quotes and retry detection.
-- Synthetic employees, including the same person in two branches. ID 0 is reserved
-- for the legacy role-switching demo and is never admitted by the staff launcher.
CREATE TABLE club.staff_assignment (
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL CHECK(actor IN ('owner','admin','coach','finance')),
    staff_id int NOT NULL CHECK(staff_id>=0), display_name text NOT NULL,
    enabled boolean NOT NULL DEFAULT true, revision int NOT NULL DEFAULT 1,
    PRIMARY KEY (tenant,venue,actor,staff_id),
    FOREIGN KEY (tenant,venue,actor) REFERENCES club.access(tenant,venue,actor)
);
INSERT INTO club.staff_assignment(tenant,venue,actor,staff_id,display_name)
SELECT tenant,venue,actor,0,'' FROM club.access WHERE actor IN ('owner','admin','coach','finance');

-- Login is a separate connection. It has no access to bookings, reports or receipts.
CREATE ROLE club_login LOGIN NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE postgres TO club_login;
GRANT USAGE ON SCHEMA club TO club_login;
GRANT EXECUTE ON FUNCTION club.actor(),club.authorize(),club.scoped(int,int) TO club_login;
ALTER TABLE club.staff_assignment ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.staff_assignment FORCE ROW LEVEL SECURITY;
GRANT SELECT,UPDATE(enabled) ON club.staff_assignment TO club_login;
CREATE POLICY login_person ON club.staff_assignment FOR SELECT TO club_login
    USING (club.scoped(tenant,venue) AND actor=club.actor() AND staff_id>0 AND enabled);
CREATE POLICY lock_person ON club.staff_assignment FOR UPDATE TO club_login
    USING (club.scoped(tenant,venue) AND actor=club.actor() AND staff_id>0 AND enabled) WITH CHECK(false);

CREATE TABLE club.tariff_session (
    session_id uuid PRIMARY KEY CHECK(session_id<>'00000000-0000-0000-0000-000000000000'),
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL,
    staff_id int NOT NULL DEFAULT 0, view_id uuid,
    CHECK ((staff_id=0)=(view_id IS NULL)),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id),
    starts_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    expires_at timestamptz NOT NULL, revoked_at timestamptz, may_edit boolean NOT NULL,
    CHECK (starts_at<expires_at),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor)
);
ALTER TABLE club.tariff_session ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.tariff_session FORCE ROW LEVEL SECURITY;
CREATE INDEX active_staff ON club.tariff_session(tenant,venue,actor,staff_id) WHERE revoked_at IS NULL;
GRANT SELECT,INSERT,UPDATE(revoked_at) ON club.tariff_session TO club_login;
CREATE POLICY issue ON club.tariff_session FOR INSERT TO club_login
    WITH CHECK (club.scoped(tenant,venue) AND actor=club.actor() AND staff_id>0 AND view_id IS NOT NULL);
CREATE POLICY own_device ON club.tariff_session FOR SELECT TO club_login
    USING (club.scoped(tenant,venue) AND staff_id>0
        AND session_id=nullif(current_setting('club.tariff_session',true),'')::uuid);
CREATE POLICY sign_out ON club.tariff_session FOR UPDATE TO club_login
    USING (club.scoped(tenant,venue) AND staff_id>0
        AND session_id=nullif(current_setting('club.tariff_session',true),'')::uuid)
    WITH CHECK (revoked_at IS NOT NULL);

CREATE ROLE club_tariff_guard NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_tariff_guard;
GRANT EXECUTE ON FUNCTION club.scoped(int,int),club.actor() TO club_tariff_guard;
-- UPDATE privilege on one column permits FOR SHARE. UPDATE results are forbidden.
GRANT SELECT,UPDATE(revoked_at) ON club.tariff_session TO club_tariff_guard;
CREATE POLICY own_session ON club.tariff_session FOR SELECT TO club_tariff_guard
    USING (club.scoped(tenant,venue) AND actor=club.actor()
        AND session_id=nullif(current_setting('club.tariff_session',true),'')::uuid);

CREATE POLICY lock_session ON club.tariff_session FOR UPDATE TO club_tariff_guard
    USING (club.scoped(tenant,venue) AND actor=club.actor()
        AND session_id=nullif(current_setting('club.tariff_session',true),'')::uuid)
    WITH CHECK (false);

-- Trigger-only writer, limited to closing sessions of the changed assignment.
CREATE ROLE club_staff_revoke NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_staff_revoke;
GRANT EXECUTE ON FUNCTION club.staff_id() TO club_staff_revoke;
GRANT SELECT(tenant,venue,actor,staff_id,revoked_at),UPDATE(revoked_at) ON club.tariff_session TO club_staff_revoke;
CREATE POLICY revoke_target ON club.tariff_session FOR SELECT TO club_staff_revoke
    USING ((tenant,venue,actor)=(current_setting('club.revoke_tenant',true)::int,
        current_setting('club.revoke_venue',true)::int,current_setting('club.revoke_role',true)));
CREATE POLICY close_target ON club.tariff_session FOR UPDATE TO club_staff_revoke
    USING (revoked_at IS NULL) WITH CHECK (revoked_at IS NOT NULL);

CREATE FUNCTION club.close_staff_sessions() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
BEGIN
    PERFORM set_config('club.revoke_tenant',OLD.tenant::text,true),set_config('club.revoke_venue',OLD.venue::text,true),
        set_config('club.revoke_role',OLD.actor,true);
    UPDATE club.tariff_session SET revoked_at=clock_timestamp()
      WHERE (tenant,venue,actor)=(OLD.tenant,OLD.venue,OLD.actor) AND revoked_at IS NULL;
    RETURN NEW;
END $$;
ALTER FUNCTION club.close_staff_sessions() OWNER TO club_staff_revoke;
CREATE TRIGGER close_staff_sessions AFTER UPDATE OF enabled,archived ON club.access
    FOR EACH ROW WHEN (OLD.actor IN ('owner','admin','coach','finance') AND (NOT NEW.enabled OR NEW.archived))
    EXECUTE FUNCTION club.close_staff_sessions();

-- Read the clock after the row wait. The shared lock orders permission changes
-- against this request until COMMIT. An absent scope or handle yields no row.
CREATE FUNCTION club.staff_session_ok(edit boolean) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    valid_from timestamptz;
    valid_to timestamptz;
    may_write boolean;
    observed timestamptz;
BEGIN
    SELECT starts_at,expires_at,may_edit INTO valid_from,valid_to,may_write
      FROM club.tariff_session
      WHERE session_id=nullif(current_setting('club.tariff_session',true),'')::uuid AND revoked_at IS NULL
        AND staff_id=club.staff_id() FOR SHARE;
    IF NOT FOUND THEN RETURN false; END IF;
    observed := clock_timestamp();
    RETURN valid_from<=observed AND observed<valid_to AND (NOT edit OR may_write);
END $$;
ALTER FUNCTION club.staff_session_ok(boolean) OWNER TO club_tariff_guard;
GRANT EXECUTE ON FUNCTION club.staff_session_ok(boolean) TO club_runtime,club_projection;

-- Resolve the author inside the transaction, after waiting for any concurrent change
-- to their assignment. A public view nonce prevents reuse of a stale tab with a new cookie.
GRANT SELECT,UPDATE(enabled) ON club.staff_assignment TO club_tariff_guard;
CREATE POLICY check_assignment ON club.staff_assignment FOR SELECT TO club_tariff_guard
    USING (club.scoped(tenant,venue) AND actor=club.actor());
CREATE POLICY lock_assignment ON club.staff_assignment FOR UPDATE TO club_tariff_guard
    USING (club.scoped(tenant,venue) AND actor=club.actor()) WITH CHECK(false);
CREATE FUNCTION club.admit_staff(expected uuid) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    person int;
    label text;
BEGIN
    SELECT a.staff_id,a.display_name INTO person,label FROM club.tariff_session s
        JOIN club.staff_assignment a USING(tenant,venue,actor,staff_id)
        WHERE s.session_id=nullif(current_setting('club.tariff_session',true),'')::uuid
          AND s.view_id=expected AND s.staff_id>0 AND a.enabled FOR SHARE OF a;
    IF NOT FOUND THEN RETURN false; END IF;
    PERFORM set_config('club.staff_id',person::text,true), set_config('club.author',label,true);
    RETURN club.staff_session_ok(false);
END $$;
ALTER FUNCTION club.admit_staff(uuid) OWNER TO club_tariff_guard;
GRANT EXECUTE ON FUNCTION club.admit_staff(uuid) TO club_runtime,club_play,club_login;
GRANT EXECUTE ON FUNCTION club.staff_session_ok(boolean) TO club_play,club_login,club_tariff_guard;
GRANT EXECUTE ON FUNCTION club.staff_id() TO club_tariff_guard;

-- Only the owner may suspend another assignment. Record the actor and invalidate
-- every device for that assignment. Restoring it never restores an old session.
GRANT SELECT,UPDATE(enabled) ON club.staff_assignment TO club_runtime;
CREATE POLICY roster ON club.staff_assignment FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor()='owner' AND staff_id>0
        AND club.staff_id()>0 AND (SELECT club.staff_session_ok(false)));
CREATE POLICY suspension ON club.staff_assignment FOR UPDATE TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor()='owner' AND staff_id>0 AND staff_id<>club.staff_id()
        AND club.staff_id()>0 AND (SELECT club.staff_session_ok(true)));
CREATE TABLE club.staff_event (
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL, staff_id int NOT NULL,
    revision int NOT NULL, enabled boolean NOT NULL, changed_by int NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,actor,staff_id,revision),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id)
);
GRANT INSERT ON club.staff_event TO club_staff_revoke;
CREATE FUNCTION club.change_staff() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
BEGIN
    PERFORM set_config('club.revoke_tenant',OLD.tenant::text,true),set_config('club.revoke_venue',OLD.venue::text,true),
        set_config('club.revoke_role',OLD.actor,true);
    NEW.revision := OLD.revision+1;
    INSERT INTO club.staff_event(tenant,venue,actor,staff_id,revision,enabled,changed_by)
        VALUES(OLD.tenant,OLD.venue,OLD.actor,OLD.staff_id,NEW.revision,NEW.enabled,club.staff_id());
    UPDATE club.tariff_session SET revoked_at=clock_timestamp()
      WHERE (tenant,venue,actor,staff_id)=(OLD.tenant,OLD.venue,OLD.actor,OLD.staff_id) AND revoked_at IS NULL;
    RETURN NEW;
END $$;
ALTER FUNCTION club.change_staff() OWNER TO club_staff_revoke;
CREATE TRIGGER change_staff BEFORE UPDATE OF enabled ON club.staff_assignment
    FOR EACH ROW WHEN (OLD.enabled IS DISTINCT FROM NEW.enabled) EXECUTE FUNCTION club.change_staff();

CREATE TABLE club.tariff_log (
    staff_id int NOT NULL DEFAULT club.staff_id(),
    author text NOT NULL DEFAULT coalesce(current_setting('club.author',true),''),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id),
    tenant int NOT NULL, venue int NOT NULL, revision int NOT NULL CHECK (revision>0),
    actor text NOT NULL CHECK (actor IN ('owner','admin')),
    request_id uuid NOT NULL, fingerprint bytea NOT NULL CHECK(octet_length(fingerprint)=32),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    action text NOT NULL CHECK(action IN ('policy','add','stop','reprice')),
    rule_id uuid, admin_edit boolean NOT NULL, same_day boolean NOT NULL,
    rules jsonb NOT NULL CHECK(jsonb_typeof(rules)='array' AND jsonb_array_length(rules)<=32),
    PRIMARY KEY (tenant,venue,revision),
    UNIQUE (tenant,venue,actor,staff_id,request_id),
    CHECK ((action='policy')=(rule_id IS NULL)),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor)
);
INSERT INTO club.tariff_log(tenant,venue,revision,actor,request_id,fingerprint,action,admin_edit,same_day,rules)
SELECT tenant,venue,1,actor,gen_random_uuid(),decode(repeat('00',32),'hex'),'policy',false,false,'[]'
FROM club.access WHERE actor='owner';
ALTER TABLE club.receipt ADD COLUMN tariff_revision int,
    ADD FOREIGN KEY (tenant,venue,tariff_revision) REFERENCES club.tariff_log(tenant,venue,revision);
ALTER TABLE club.tariff_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.tariff_log FORCE ROW LEVEL SECURITY;

CREATE POLICY tariff_history ON club.tariff_log FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin')
        AND (SELECT club.staff_session_ok(false)));
GRANT SELECT, INSERT ON club.tariff_log TO club_runtime;
CREATE POLICY tariff_quotes ON club.tariff_log FOR SELECT TO club_projection
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin','player','guest','coach'));
GRANT SELECT(tenant,venue,revision,rules,admin_edit,same_day) ON club.tariff_log TO club_projection;

-- The invitation board and customer calendar need prices, never audit data or management access.
CREATE FUNCTION club.tariff_sheet(t int,v int) RETURNS TABLE(rev int,items jsonb)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT revision,rules FROM club.tariff_log WHERE tenant=t AND venue=v ORDER BY revision DESC LIMIT 1
$$;
ALTER FUNCTION club.tariff_sheet(int,int) OWNER TO club_projection;
GRANT EXECUTE ON FUNCTION club.tariff_sheet(int,int) TO club_runtime,club_play;

-- Staff cannot grant themselves authority or switch the effective-date policy.
CREATE FUNCTION club.tariff_permitted(t int,v int,n int,op text,delegated boolean,immediate boolean)
RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT n=revision+1 AND (club.actor()='owner' OR
        (club.actor()='admin' AND op IN ('add','stop','reprice') AND admin_edit AND delegated AND same_day=immediate))
    FROM club.tariff_log WHERE tenant=t AND venue=v AND (SELECT club.staff_session_ok(true))
    ORDER BY revision DESC LIMIT 1
$$;
ALTER FUNCTION club.tariff_permitted(int,int,int,text,boolean,boolean) OWNER TO club_projection;
GRANT EXECUTE ON FUNCTION club.tariff_permitted(int,int,int,text,boolean,boolean) TO club_runtime;
CREATE POLICY tariff_change ON club.tariff_log FOR INSERT TO club_runtime
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id()
        AND author=coalesce(current_setting('club.author',true),'')
        AND (SELECT club.staff_session_ok(true))
        AND club.tariff_permitted(tenant,venue,revision,action,admin_edit,same_day));
