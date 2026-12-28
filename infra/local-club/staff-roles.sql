CREATE POLICY verified_account ON club.staff_account FOR SELECT TO club_login
    USING (club.scoped(tenant,venue) AND EXISTS (
        SELECT FROM club.staff_identity i WHERE (i.tenant,i.venue,i.identity_id)=
            (staff_account.tenant,staff_account.venue,staff_account.identity_id)));

-- After admission, expose the person's other enabled roles, never the identity or digest.
CREATE ROLE club_role_list NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_role_list;
GRANT EXECUTE ON FUNCTION club.scoped(int,int),club.actor(),club.staff_id(),club.staff_session_ok(boolean)
    TO club_role_list;
GRANT SELECT(tenant,venue,actor,staff_id,identity_id) ON club.staff_account TO club_role_list;
GRANT SELECT(tenant,venue,actor,staff_id,enabled) ON club.staff_assignment TO club_role_list;
CREATE POLICY own_site_links ON club.staff_account FOR SELECT TO club_role_list USING (club.scoped(tenant,venue));
CREATE POLICY own_site_roles ON club.staff_assignment FOR SELECT TO club_role_list
    USING (club.scoped(tenant,venue) AND staff_id>0 AND enabled);
CREATE FUNCTION club.staff_roles() RETURNS text[]
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT array_agg(b.actor ORDER BY b.actor)
    FROM club.staff_account a JOIN club.staff_account b USING(tenant,venue,identity_id)
    JOIN club.staff_assignment r ON (r.tenant,r.venue,r.actor,r.staff_id)=(b.tenant,b.venue,b.actor,b.staff_id)
    WHERE a.actor=club.actor() AND a.staff_id=club.staff_id() AND (SELECT club.staff_session_ok(false))
$$;
ALTER FUNCTION club.staff_roles() OWNER TO club_role_list;
GRANT EXECUTE ON FUNCTION club.staff_roles() TO club_login;

-- Credential lookup can offer role labels, never issue a session or select a
-- person's details. A suspended tenant offers no choices. Signing in still
-- requires the complete joined D2 check on the explicitly selected role.
GRANT USAGE ON SCHEMA migo_c1_read TO club_role_list;
GRANT SELECT(tenant,enabled) ON migo_c1_read.tenant_state TO club_role_list;
GRANT SELECT(tenant,venue,identity_id) ON club.staff_identity TO club_role_list;
ALTER POLICY verified_identity ON club.staff_identity TO club_login,club_role_list;
CREATE FUNCTION club.login_roles() RETURNS text[]
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT array_agg(a.actor ORDER BY a.actor)
    FROM club.staff_identity i JOIN club.staff_account a USING(tenant,venue,identity_id)
    JOIN club.staff_assignment r USING(tenant,venue,actor,staff_id)
    JOIN migo_c1_read.tenant_state t USING(tenant)
    WHERE t.enabled AND r.enabled
$$;
ALTER FUNCTION club.login_roles() OWNER TO club_role_list;
GRANT EXECUTE ON FUNCTION club.login_roles() TO club_login;

CREATE POLICY list_enabled_tenant ON migo_c1_read.tenant_state FOR SELECT TO club_role_list
    USING (enabled AND tenant::text=current_setting('club.tenant',true));

GRANT INSERT ON club.staff_identity TO club_enroll;
CREATE POLICY new_identity ON club.staff_identity FOR INSERT TO club_enroll WITH CHECK (tenant=1 AND venue=1);
CREATE OR REPLACE FUNCTION club.enroll(rows_json jsonb) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    member record;
    person int;
BEGIN
    PERFORM pg_advisory_xact_lock(hashtext('club:roster:1:1'),1);
    SELECT coalesce(max(staff_id),0) INTO person FROM club.staff_assignment;
    INSERT INTO club.staff_identity(tenant,venue,identity_id,digest)
        SELECT DISTINCT 1,1,x.identity,decode(x.digest,'hex')
        FROM jsonb_to_recordset(rows_json) AS x(identity uuid,digest text);
    FOR member IN SELECT * FROM jsonb_to_recordset(rows_json) AS x(identity uuid,actor text,label text)
    LOOP
        IF length(member.label) NOT BETWEEN 1 AND 80 OR EXISTS (
            SELECT FROM club.staff_assignment WHERE actor=member.actor
            AND casefold(display_name COLLATE "pg_unicode_fast")=casefold(member.label COLLATE "pg_unicode_fast")
        ) THEN RAISE EXCEPTION 'Duplicate or invalid staff label'; END IF;
        person := person+1;
        INSERT INTO club.staff_assignment(tenant,venue,actor,staff_id,display_name)
            VALUES(1,1,member.actor,person,member.label);
        INSERT INTO club.staff_account(tenant,venue,actor,staff_id,identity_id)
            VALUES(1,1,member.actor,person,member.identity);
        IF member.actor='coach' THEN
            INSERT INTO club.coach_calendar(tenant,venue,staff_id) VALUES(1,1,person);
        END IF;
    END LOOP;
END $$;
ALTER FUNCTION club.enroll(jsonb) OWNER TO club_enroll;
GRANT EXECUTE ON FUNCTION club.enroll(jsonb) TO club_restart;
