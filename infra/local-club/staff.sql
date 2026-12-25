-- LocalClub only. A durable account is distinct from any one sign-in or role.
-- The loader generates high-entropy access codes and sends only their digests.
CREATE TABLE club.staff_identity (
    tenant int NOT NULL, venue int NOT NULL, identity_id uuid NOT NULL,
    digest bytea NOT NULL CHECK(octet_length(digest)=32),
    PRIMARY KEY (tenant,venue,identity_id), UNIQUE(tenant,venue,digest)
);
ALTER TABLE club.staff_identity ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.staff_identity FORCE ROW LEVEL SECURITY;
GRANT SELECT ON club.staff_identity TO club_login;
CREATE POLICY verified_identity ON club.staff_identity FOR SELECT TO club_login
    USING (club.scoped(tenant,venue) AND digest=decode(current_setting('club.login_digest',true),'hex'));

-- Stable, independent D2 principals. A credential proves identity, never a union of privileges.
CREATE TABLE club.staff_account (
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL, staff_id int NOT NULL CHECK(staff_id>0),
    account_id uuid NOT NULL DEFAULT gen_random_uuid(), identity_id uuid NOT NULL,
    PRIMARY KEY (tenant,venue,account_id), UNIQUE(tenant,venue,identity_id,actor),
    FOREIGN KEY(tenant,venue,identity_id) REFERENCES club.staff_identity,
    UNIQUE(tenant,venue,actor,staff_id),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id)
);
ALTER TABLE club.staff_account ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.staff_account FORCE ROW LEVEL SECURITY;
GRANT SELECT ON club.staff_account TO club_login;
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

-- A restart never needs the bootstrap superuser. Only the launcher checks
-- the installation, optionally appends staff and closes old sessions before HTTP.
CREATE TABLE club.installation (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton), id uuid NOT NULL, format int NOT NULL
);
CREATE ROLE club_restart LOGIN NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE postgres TO club_restart;
GRANT USAGE ON SCHEMA club TO club_restart;
GRANT SELECT ON club.installation TO club_restart;
GRANT SELECT(revoked_at), UPDATE(revoked_at) ON club.tariff_session TO club_restart;
CREATE POLICY restart_read ON club.tariff_session FOR SELECT TO club_restart USING (true);
CREATE POLICY restart_close ON club.tariff_session FOR UPDATE TO club_restart
    USING (revoked_at IS NULL) WITH CHECK (revoked_at IS NOT NULL);

-- ISO week, one [from, until) pair per day in venue hours. 0,0 denotes a day off.
CREATE FUNCTION club.valid_hours(h int[]) RETURNS boolean LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT array_dims(h)='[1:14]' AND array_position(h,NULL) IS NULL AND NOT EXISTS (
        SELECT FROM generate_series(1,13,2) i WHERE NOT
          ((h[i]=0 AND h[i+1]=0) OR (h[i]>=9 AND h[i+1]<=21 AND h[i]<h[i+1])))
$$;
CREATE FUNCTION club.on_shift(h int[], at_hour timestamptz) RETURNS boolean LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT h[i-1]<=hr AND hr<h[i] FROM (
        SELECT extract(isodow FROM local_time)::int*2 i, extract(hour FROM local_time)::int hr
        FROM (SELECT at_hour AT TIME ZONE 'Asia/Novosibirsk' local_time) local_clock
    ) bounds
$$;
CREATE TABLE club.coach_calendar (
    tenant int NOT NULL, venue int NOT NULL, staff_id int NOT NULL CHECK(staff_id>0),
    actor text NOT NULL DEFAULT 'coach' CHECK(actor='coach'),
    hours int[] NOT NULL DEFAULT ARRAY[9,21,9,21,9,21,9,21,9,21,9,21,9,21] CHECK(club.valid_hours(hours) IS TRUE),
    revision int NOT NULL DEFAULT 1 CHECK(revision>0),
    PRIMARY KEY (tenant,venue,staff_id),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id)
);
ALTER TABLE club.entry ADD FOREIGN KEY (tenant,venue,coach_id) REFERENCES club.coach_calendar(tenant,venue,staff_id);
CREATE INDEX scheduled_lessons ON club.entry(tenant,venue,coach_id,starts)
    WHERE coach_id IS NOT NULL AND status='confirmed';
ALTER TABLE club.coach_calendar ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.coach_calendar FORCE ROW LEVEL SECURITY;
GRANT SELECT,UPDATE(hours) ON club.coach_calendar TO club_runtime;
GRANT EXECUTE ON FUNCTION club.valid_hours(int[]),club.on_shift(int[],timestamptz) TO club_runtime;
CREATE POLICY edit_hours ON club.coach_calendar TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor()='owner' AND club.staff_id()>0
       AND (SELECT club.staff_session_ok(true)));

-- Only explicitly scoped projections can see a trainer without the owner role.
CREATE ROLE club_coach_guard NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_coach_guard;
GRANT SELECT ON club.access TO club_coach_guard;
GRANT EXECUTE ON FUNCTION club.scoped(int,int),club.allowed(int,int),club.actor(),club.staff_id(),
    club.on_shift(int[],timestamptz),club.staff_session_ok(boolean) TO club_coach_guard;
GRANT SELECT,UPDATE(hours) ON club.coach_calendar TO club_coach_guard;
GRANT SELECT,UPDATE(enabled) ON club.staff_assignment TO club_coach_guard;
GRANT SELECT(tenant,venue,coach_id,starts,status,id) ON club.entry TO club_coach_guard;
CREATE POLICY personal_calendar ON club.coach_calendar TO club_coach_guard
    USING (club.allowed(tenant,venue) AND (club.actor() IN ('player','guest','admin')
        OR club.actor()='coach' AND staff_id=club.staff_id())) WITH CHECK(false);
CREATE POLICY trainer ON club.staff_assignment TO club_coach_guard
    USING (club.allowed(tenant,venue) AND actor='coach' AND staff_id>0
        AND (club.actor() IN ('player','guest','admin') OR club.actor()='coach' AND staff_id=club.staff_id()))
    WITH CHECK(false);
CREATE POLICY personal_times ON club.entry FOR SELECT TO club_coach_guard
    USING (club.allowed(tenant,venue) AND coach_id IS NOT NULL AND (club.actor() IN ('player','guest','admin')
        OR club.actor()='coach' AND coach_id=club.staff_id()
        OR club.actor()='owner' AND club.staff_id()>0 AND (SELECT club.staff_session_ok(true))));

CREATE FUNCTION club.coaches() RETURNS TABLE(person int,label text,hours int[],enabled boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT c.staff_id,a.display_name,c.hours,a.enabled FROM club.coach_calendar c
    JOIN club.staff_assignment a USING(tenant,venue,actor,staff_id)
    WHERE a.enabled OR club.actor()='admin' ORDER BY c.staff_id
$$;
CREATE FUNCTION club.lesson_times(first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(slot timestamptz, person int)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT starts,coach_id FROM club.entry
    WHERE starts>=first_slot AND starts<until_slot AND status<>'cancelled'
$$;
-- Call after the ordered hour locks. A shift edit must wait for this booking,
-- or the booking rechecks the updated shift and enabled flag before writing.
CREATE FUNCTION club.take_coach(person int, at_hour timestamptz, moving uuid) RETURNS int
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT c.staff_id FROM club.coach_calendar c JOIN club.staff_assignment a USING(tenant,venue,actor,staff_id)
    WHERE club.actor() IN ('player','guest','admin') AND (person=0 OR c.staff_id=person)
      AND a.enabled AND club.on_shift(c.hours,at_hour) AND NOT EXISTS (
        SELECT FROM club.entry e WHERE (e.tenant,e.venue,e.coach_id)=(c.tenant,c.venue,c.staff_id)
        AND e.starts=at_hour AND e.status<>'cancelled' AND e.id IS DISTINCT FROM moving)
    ORDER BY c.staff_id LIMIT 1 FOR SHARE OF a,c
$$;
CREATE FUNCTION club.shift_conflict(person int, proposed int[]) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT EXISTS (SELECT FROM club.entry WHERE club.actor()='owner' AND coach_id=person AND status='confirmed'
        AND starts+interval '1 hour'>statement_timestamp() AND NOT club.on_shift(proposed,starts))
$$;
ALTER FUNCTION club.coaches() OWNER TO club_coach_guard;
ALTER FUNCTION club.lesson_times(timestamptz,timestamptz) OWNER TO club_coach_guard;
ALTER FUNCTION club.take_coach(int,timestamptz,uuid) OWNER TO club_coach_guard;
ALTER FUNCTION club.shift_conflict(int,int[]) OWNER TO club_coach_guard;
GRANT EXECUTE ON FUNCTION club.coaches(),club.lesson_times(timestamptz,timestamptz),
    club.take_coach(int,timestamptz,uuid) TO club_runtime,club_play;
GRANT EXECUTE ON FUNCTION club.shift_conflict(int,int[]) TO club_runtime;
GRANT EXECUTE ON FUNCTION club.held(int,int,timestamptz,timestamptz) TO club_runtime;

-- The owner changing a shift and its previous hours are recorded atomically.
CREATE TABLE club.shift_event (
    tenant int NOT NULL, venue int NOT NULL, staff_id int NOT NULL,
    revision int NOT NULL, previous int[] NOT NULL, hours int[] NOT NULL, changed_by int NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,venue,staff_id,revision),
    FOREIGN KEY(tenant,venue,staff_id) REFERENCES club.coach_calendar(tenant,venue,staff_id)
);
GRANT INSERT ON club.shift_event TO club_staff_revoke;
CREATE FUNCTION club.change_shift() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
BEGIN
    NEW.revision := OLD.revision + 1;
    INSERT INTO club.shift_event(tenant,venue,staff_id,revision,previous,hours,changed_by)
        VALUES(OLD.tenant,OLD.venue,OLD.staff_id,NEW.revision,OLD.hours,NEW.hours,club.staff_id());
    RETURN NEW;
END $$;
ALTER FUNCTION club.change_shift() OWNER TO club_staff_revoke;
CREATE TRIGGER change_shift BEFORE UPDATE OF hours ON club.coach_calendar
    FOR EACH ROW WHEN (OLD.hours IS DISTINCT FROM NEW.hours) EXECUTE FUNCTION club.change_shift();

-- A generic invitation still holds the whole coaching option for its hour.
-- Actual lessons consume only their individual trainer. A synthetic key 0 means
-- there is no remaining trainer on shift, even if a court is still free.
GRANT SELECT(tenant,venue) ON club.staff_account TO club_projection;
CREATE POLICY has_roster ON club.staff_account FOR SELECT TO club_projection
    USING (club.allowed(tenant,venue) AND club.actor() IN ('player','guest','admin'));
GRANT SELECT(coach_id) ON club.entry TO club_projection;
GRANT EXECUTE ON FUNCTION club.coaches(),club.lesson_times(timestamptz,timestamptz),
    club.on_shift(int[],timestamptz) TO club_projection;

CREATE OR REPLACE FUNCTION club.occupied(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(slot timestamptz, court_no int, coached boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH roster AS MATERIALIZED (SELECT * FROM club.coaches() WHERE enabled),
    training AS MATERIALIZED (SELECT * FROM club.lesson_times(first_slot,until_slot))
    SELECT starts,court,coach AND coach_id IS NULL FROM club.entry
    WHERE tenant=t AND venue=v AND starts >= first_slot AND starts < until_slot AND status <> 'cancelled'
    UNION ALL
    SELECT starts,court,coach FROM club.court_line
    WHERE tenant=t AND venue=v AND starts >= first_slot AND starts < until_slot AND expires > statement_timestamp()
    UNION ALL
    SELECT instant,0,true
    FROM generate_series(first_slot,least(until_slot,first_slot+interval '7 days')-interval '1 hour',interval '1 hour') instant
    WHERE EXISTS(SELECT FROM club.staff_account WHERE tenant=t AND venue=v)
       AND NOT EXISTS (SELECT FROM roster r WHERE club.on_shift(r.hours,instant) AND NOT EXISTS (
            SELECT FROM training b WHERE b.slot=instant AND b.person=r.person))
$$;

-- Offline, append-only enrollment for the synthetic Home roster. No HTTP role can enroll.
CREATE ROLE club_enroll NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_enroll;
GRANT EXECUTE ON FUNCTION club.valid_hours(int[]) TO club_enroll;
GRANT SELECT,INSERT ON club.staff_assignment TO club_enroll;
GRANT INSERT ON club.staff_identity,club.staff_account,club.coach_calendar TO club_enroll;
CREATE POLICY new_identity ON club.staff_identity FOR INSERT TO club_enroll WITH CHECK (tenant=1 AND venue=1);
CREATE POLICY new_assignment ON club.staff_assignment FOR INSERT TO club_enroll
    WITH CHECK (tenant=1 AND venue=1 AND staff_id>0);
CREATE POLICY existing_names ON club.staff_assignment FOR SELECT TO club_enroll
    USING (tenant=1 AND venue=1 AND staff_id>0);
CREATE POLICY new_account ON club.staff_account FOR INSERT TO club_enroll WITH CHECK (tenant=1 AND venue=1);
CREATE POLICY new_calendar ON club.coach_calendar FOR INSERT TO club_enroll WITH CHECK (tenant=1 AND venue=1);
CREATE FUNCTION club.enroll(rows_json jsonb) RETURNS void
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
