-- Private LocalClub only. Compatible facts for PostgresVenueAuthority's joined
-- query. No Stand logins, legacy session tables or production migration.
CREATE SCHEMA migo_session_store;
CREATE SCHEMA migo_c1_read;
CREATE SCHEMA migo_d2_scope;
CREATE ROLE club_d2_issuer NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_d2_issuer;
GRANT USAGE ON SCHEMA migo_session_store,migo_c1_read,migo_d2_scope
    TO club_d2_issuer,club_tariff_guard,club_runtime,club_play,club_login;

-- Local site numbers are not authority identifiers. Resolve both on the server.
CREATE TABLE migo_c1_read.tenant_state (
    tenant int UNIQUE NOT NULL, tenant_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    enabled boolean NOT NULL DEFAULT true, revision bigint NOT NULL DEFAULT 1,
    UNIQUE(tenant,tenant_id)
);
CREATE TABLE club.d2_site (
    tenant int NOT NULL, venue int NOT NULL, tenant_id uuid NOT NULL, venue_id uuid NOT NULL DEFAULT gen_random_uuid(),
    PRIMARY KEY(tenant,venue), UNIQUE(tenant_id,venue_id),
    FOREIGN KEY(tenant,tenant_id) REFERENCES migo_c1_read.tenant_state(tenant,tenant_id)
);
INSERT INTO migo_c1_read.tenant_state(tenant) SELECT DISTINCT tenant FROM club.access;
INSERT INTO club.d2_site(tenant,venue,tenant_id)
    SELECT DISTINCT tenant,venue,tenant_id FROM club.access JOIN migo_c1_read.tenant_state USING(tenant);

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

-- One D2 principal per assignment, even for roles linked to the same personal
-- credential. Revocation of one admission must not close a sibling assignment.
CREATE TABLE club.d2_account (
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL, staff_id int NOT NULL,
    account_id uuid NOT NULL UNIQUE,
    PRIMARY KEY(tenant,venue,actor,staff_id),
    CHECK ((actor IN ('player','guest') AND staff_id=0) OR
           (actor IN ('owner','admin','finance','coach') AND staff_id>0)),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor)
);
CREATE TABLE migo_session_store.membership_admission (
    tenant_id uuid NOT NULL REFERENCES migo_c1_read.tenant_state,
    account_id uuid NOT NULL REFERENCES club.d2_account(account_id),
    admission_id uuid NOT NULL DEFAULT gen_random_uuid(),
    admitted_at timestamptz NOT NULL DEFAULT clock_timestamp() CHECK(isfinite(admitted_at)),
    revoked_at timestamptz CHECK(isfinite(revoked_at)),
    PRIMARY KEY(tenant_id,account_id,admission_id)
);
CREATE UNIQUE INDEX one_open_admission ON migo_session_store.membership_admission(tenant_id,account_id)
    WHERE revoked_at IS NULL;
CREATE TABLE migo_c1_read.venue_grant (
    tenant_id uuid NOT NULL, account_id uuid NOT NULL, venue_id uuid NOT NULL,
    active boolean NOT NULL DEFAULT true, revision bigint NOT NULL DEFAULT 1,
    PRIMARY KEY(tenant_id,account_id,venue_id),
    FOREIGN KEY(tenant_id,venue_id) REFERENCES club.d2_site(tenant_id,venue_id)
);
CREATE TABLE migo_d2_scope.venue_admission (
    tenant_id uuid NOT NULL, account_id uuid NOT NULL, admission_id uuid NOT NULL, venue_id uuid NOT NULL,
    PRIMARY KEY(tenant_id,account_id,admission_id,venue_id),
    FOREIGN KEY(tenant_id,account_id,admission_id) REFERENCES migo_session_store.membership_admission,
    FOREIGN KEY(tenant_id,account_id,venue_id) REFERENCES migo_c1_read.venue_grant
);
CREATE TABLE migo_session_store.verified_session (
    tenant_id uuid NOT NULL, account_id uuid NOT NULL, admission_id uuid NOT NULL,
    session_id uuid NOT NULL DEFAULT gen_random_uuid() UNIQUE,
    -- Private mapping, excluded from all API column grants.
    handle uuid UNIQUE REFERENCES club.tariff_session(session_id) CHECK(handle<>session_id),
    client_device uuid UNIQUE CHECK(client_device<>session_id),
    access_version int CHECK(access_version>0),
    CHECK(num_nonnulls(handle,client_device)=1 AND (client_device IS NULL)=(access_version IS NULL)),
    starts_at timestamptz NOT NULL CHECK(isfinite(starts_at)),
    expires_at timestamptz NOT NULL CHECK(isfinite(expires_at) AND starts_at<expires_at),
    revoked_at timestamptz CHECK(isfinite(revoked_at)),
    PRIMARY KEY(tenant_id,session_id),
    FOREIGN KEY(tenant_id,account_id,admission_id) REFERENCES migo_session_store.membership_admission
);
CREATE INDEX sessions_by_admission ON migo_session_store.verified_session(tenant_id,account_id,admission_id);

-- Only trigger functions own issuance. Reader roles cannot grant, revoke,
-- extend or change an identity. A revoked fact is never reopened.
GRANT SELECT ON club.d2_account TO club_d2_issuer,club_tariff_guard;
GRANT INSERT ON club.d2_account TO club_d2_issuer;
GRANT EXECUTE ON FUNCTION club.scoped(int,int),club.actor() TO club_d2_issuer;
GRANT SELECT ON club.d2_site TO club_d2_issuer,club_tariff_guard;
GRANT SELECT,INSERT,UPDATE(revoked_at) ON migo_session_store.membership_admission,
    migo_session_store.verified_session TO club_d2_issuer;
GRANT SELECT,INSERT,UPDATE(active,revision) ON migo_c1_read.venue_grant TO club_d2_issuer;
GRANT SELECT,INSERT ON migo_d2_scope.venue_admission TO club_d2_issuer;

CREATE FUNCTION club.d2_attach() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
BEGIN
    INSERT INTO club.d2_account VALUES(NEW.tenant,NEW.venue,NEW.actor,NEW.staff_id,NEW.account_id);
    RETURN NEW;
END $$;
ALTER FUNCTION club.d2_attach() OWNER TO club_d2_issuer;
CREATE TRIGGER d2_attach AFTER INSERT ON club.staff_account FOR EACH ROW EXECUTE FUNCTION club.d2_attach();

CREATE FUNCTION club.d2_assign() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    t uuid;
    v uuid;
    subject uuid;
    admission uuid;
    enabled boolean := true;
    person int;
BEGIN
    IF TG_TABLE_NAME='access' THEN
        person := 0;
        enabled := NEW.enabled AND NOT NEW.archived;
    ELSE
        person := NEW.staff_id;
        IF TG_OP='UPDATE' THEN enabled := NEW.enabled; END IF;
    END IF;
    SELECT d.tenant_id,d.venue_id,a.account_id INTO STRICT t,v,subject
    FROM club.d2_site d JOIN club.d2_account a USING(tenant,venue)
    WHERE (a.tenant,a.venue,a.actor,a.staff_id)=(NEW.tenant,NEW.venue,NEW.actor,person);
    IF NOT enabled THEN
        UPDATE migo_session_store.verified_session SET revoked_at=clock_timestamp()
            WHERE tenant_id=t AND account_id=subject AND revoked_at IS NULL;
        UPDATE migo_session_store.membership_admission SET revoked_at=clock_timestamp()
            WHERE tenant_id=t AND account_id=subject AND revoked_at IS NULL;
        UPDATE migo_c1_read.venue_grant SET active=false,revision=revision+1
            WHERE tenant_id=t AND account_id=subject AND venue_id=v;
        RETURN NEW;
    END IF;
    INSERT INTO migo_session_store.membership_admission(tenant_id,account_id) VALUES(t,subject)
        RETURNING admission_id INTO admission;
    INSERT INTO migo_c1_read.venue_grant AS g(tenant_id,account_id,venue_id) VALUES(t,subject,v)
        ON CONFLICT(tenant_id,account_id,venue_id) DO UPDATE SET active=true,revision=g.revision+1;
    INSERT INTO migo_d2_scope.venue_admission VALUES(t,subject,admission,v);
    RETURN NEW;
END $$;
ALTER FUNCTION club.d2_assign() OWNER TO club_d2_issuer;
CREATE TRIGGER d2_enroll AFTER INSERT ON club.d2_account FOR EACH ROW EXECUTE FUNCTION club.d2_assign();
INSERT INTO club.d2_account
    SELECT tenant,venue,actor,0,gen_random_uuid() FROM club.access WHERE actor IN ('player','guest');
CREATE TRIGGER d2_client_change AFTER UPDATE OF enabled,archived ON club.access
    FOR EACH ROW WHEN(NEW.actor IN ('player','guest') AND
        (OLD.enabled AND NOT OLD.archived)<>(NEW.enabled AND NOT NEW.archived)) EXECUTE FUNCTION club.d2_assign();
CREATE TRIGGER d2_change AFTER UPDATE OF enabled ON club.staff_assignment
    FOR EACH ROW WHEN(NEW.staff_id>0 AND OLD.enabled<>NEW.enabled) EXECUTE FUNCTION club.d2_assign();

CREATE FUNCTION club.d2_device() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
BEGIN
    IF TG_OP='UPDATE' THEN
        UPDATE migo_session_store.verified_session SET revoked_at=clock_timestamp()
            WHERE handle=NEW.session_id AND revoked_at IS NULL;
        RETURN NEW;
    END IF;
    -- Signing in never creates an admission or repairs missing permissions.
    -- If no fact is issued the joined check denies login and rolls back.
    INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,handle,starts_at,expires_at)
        SELECT d.tenant_id,a.account_id,m.admission_id,NEW.session_id,NEW.starts_at,NEW.expires_at
        FROM club.d2_site d JOIN club.d2_account a USING(tenant,venue)
        JOIN migo_session_store.membership_admission m ON (m.tenant_id,m.account_id)=(d.tenant_id,a.account_id)
        WHERE (a.tenant,a.venue,a.actor,a.staff_id)=(NEW.tenant,NEW.venue,NEW.actor,NEW.staff_id)
          AND m.revoked_at IS NULL AND NEW.revoked_at IS NULL;
    RETURN NEW;
END $$;
ALTER FUNCTION club.d2_device() OWNER TO club_d2_issuer;
CREATE TRIGGER d2_open AFTER INSERT ON club.tariff_session FOR EACH ROW
    WHEN(NEW.staff_id>0) EXECUTE FUNCTION club.d2_device();
CREATE TRIGGER d2_close AFTER UPDATE OF revoked_at ON club.tariff_session FOR EACH ROW
    WHEN(NEW.staff_id>0 AND OLD.revoked_at IS NULL AND NEW.revoked_at IS NOT NULL) EXECUTE FUNCTION club.d2_device();

-- D2 issuance after checking the synthetic player/guest challenge. The
-- server uses an independent opaque device ID. No customer cookie in SQL.
CREATE FUNCTION club.d2_client_open(device uuid,version int) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
BEGIN
    INSERT INTO migo_session_store.verified_session
        (tenant_id,account_id,admission_id,client_device,access_version,starts_at,expires_at)
    SELECT d.tenant_id,a.account_id,m.admission_id,device,version,statement_timestamp(),
        statement_timestamp()+interval '30 minutes'
    FROM club.d2_site d JOIN club.d2_account a USING(tenant,venue)
    JOIN migo_session_store.membership_admission m ON (m.tenant_id,m.account_id)=(d.tenant_id,a.account_id)
    WHERE club.scoped(a.tenant,a.venue) AND a.actor=club.actor() AND a.staff_id=0
        AND m.revoked_at IS NULL;
    RETURN FOUND;
END $$;
CREATE FUNCTION club.d2_client_close(device uuid) RETURNS void
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    UPDATE migo_session_store.verified_session s SET revoked_at=clock_timestamp()
    FROM club.d2_account a WHERE s.client_device=device AND s.revoked_at IS NULL
        AND a.account_id=s.account_id AND a.staff_id=0 AND club.scoped(a.tenant,a.venue)
$$;
CREATE FUNCTION club.d2_client_policy() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
BEGIN
    UPDATE migo_session_store.verified_session s SET revoked_at=clock_timestamp()
    FROM club.d2_account a WHERE a.account_id=s.account_id AND a.staff_id=0
        AND (a.tenant,a.venue)=(NEW.tenant,NEW.venue)
        AND s.access_version<>NEW.access_version AND s.revoked_at IS NULL;
    RETURN NEW;
END $$;
CREATE FUNCTION club.d2_client_restart() RETURNS void
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    UPDATE migo_session_store.verified_session SET revoked_at=clock_timestamp()
        WHERE client_device IS NOT NULL AND revoked_at IS NULL
$$;
ALTER FUNCTION club.d2_client_open(uuid,int) OWNER TO club_d2_issuer;
ALTER FUNCTION club.d2_client_close(uuid) OWNER TO club_d2_issuer;
ALTER FUNCTION club.d2_client_policy() OWNER TO club_d2_issuer;
ALTER FUNCTION club.d2_client_restart() OWNER TO club_d2_issuer;
GRANT EXECUTE ON FUNCTION club.d2_client_open(uuid,int),club.d2_client_close(uuid) TO club_runtime;
GRANT EXECUTE ON FUNCTION club.d2_client_restart() TO club_restart;
CREATE TRIGGER d2_policy AFTER INSERT ON club.options FOR EACH ROW EXECUTE FUNCTION club.d2_client_policy();

-- Lock the exact staff device, admission, tenant and grant before observing
-- time, including on repeatable-read reports. Closing another device does
-- not require an exclusive lock on any shared permission row.
GRANT SELECT,UPDATE(revoked_at) ON migo_session_store.verified_session,
    migo_session_store.membership_admission TO club_tariff_guard;
GRANT SELECT,UPDATE(revision) ON migo_c1_read.tenant_state,migo_c1_read.venue_grant TO club_tariff_guard;
CREATE FUNCTION club.d2_binding()
RETURNS TABLE(tenant_id uuid,account_id uuid,venue_id uuid,session_id uuid,admission_id uuid)
-- Start at the single bound device and follow its keys. Limit the
-- planner's join enumeration only inside this function, on each call.
LANGUAGE sql VOLATILE SECURITY DEFINER
SET search_path = pg_catalog,pg_temp SET join_collapse_limit = 1 AS $$
    WITH binding AS MATERIALIZED (
        SELECT h.tenant,h.venue,h.actor,h.staff_id,h.session_id AS device,true AS staff
        FROM club.tariff_session h
        WHERE h.session_id=nullif(current_setting('club.tariff_session',true),'')::uuid
          AND h.staff_id=club.staff_id() AND h.staff_id>0 AND h.revoked_at IS NULL
        UNION ALL
        SELECT a.tenant,a.venue,a.actor,0,nullif(current_setting('club.client_device',true),'')::uuid,false
        FROM club.d2_account a
        WHERE a.staff_id=0 AND club.scoped(a.tenant,a.venue)
          AND (a.actor=club.actor() OR club.actor()='visitor')
    )
    SELECT d.tenant_id,a.account_id,d.venue_id,s.session_id,m.admission_id
    FROM binding h
    JOIN club.d2_account a USING(tenant,venue,actor,staff_id)
    JOIN club.d2_site d USING(tenant,venue)
    JOIN migo_session_store.verified_session s ON (s.account_id,s.tenant_id)=(a.account_id,d.tenant_id)
        AND ((h.staff AND s.handle=h.device) OR (NOT h.staff AND s.client_device=h.device))
    JOIN migo_session_store.membership_admission m
        ON (m.tenant_id,m.account_id,m.admission_id)=(s.tenant_id,s.account_id,s.admission_id)
    JOIN migo_c1_read.tenant_state t ON t.tenant_id=d.tenant_id
    JOIN migo_c1_read.venue_grant g ON (g.tenant_id,g.account_id,g.venue_id)=(d.tenant_id,a.account_id,d.venue_id)
    FOR SHARE OF s,m,t,g
$$;
ALTER FUNCTION club.d2_binding() OWNER TO club_tariff_guard;
GRANT EXECUTE ON FUNCTION club.d2_binding() TO club_runtime,club_play,club_login;

-- Transaction-local tenant and subject come exclusively from d2_binding().
-- The API cannot select the mapping or any other device's session ID.
GRANT SELECT(tenant_id,enabled,revision) ON migo_c1_read.tenant_state TO club_runtime,club_play,club_login;
GRANT SELECT(tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO club_runtime,club_play,club_login;
GRANT SELECT(tenant_id,account_id,admission_id,admitted_at,revoked_at) ON migo_session_store.membership_admission
    TO club_runtime,club_play,club_login;
GRANT SELECT(tenant_id,account_id,venue_id,active,revision) ON migo_c1_read.venue_grant TO club_runtime,club_play,club_login;
GRANT SELECT(tenant_id,account_id,admission_id,venue_id) ON migo_d2_scope.venue_admission TO club_runtime,club_play,club_login;
ALTER TABLE migo_c1_read.tenant_state ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.tenant_state FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.venue_grant ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.venue_grant FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_session_store.membership_admission ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_session_store.membership_admission FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_session_store.verified_session ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_session_store.verified_session FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d2_scope.venue_admission ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d2_scope.venue_admission FORCE ROW LEVEL SECURITY;
CREATE POLICY list_enabled_tenant ON migo_c1_read.tenant_state FOR SELECT TO club_role_list
    USING (enabled AND tenant::text=current_setting('club.tenant',true));
CREATE POLICY lock_tenant ON migo_c1_read.tenant_state TO club_tariff_guard USING(true) WITH CHECK(false);
CREATE POLICY lock_grant ON migo_c1_read.venue_grant TO club_tariff_guard USING(true) WITH CHECK(false);
CREATE POLICY lock_session ON migo_session_store.verified_session TO club_tariff_guard USING(true) WITH CHECK(false);
CREATE POLICY lock_admission ON migo_session_store.membership_admission TO club_tariff_guard USING(true) WITH CHECK(false);
CREATE POLICY issue_grant ON migo_c1_read.venue_grant TO club_d2_issuer USING(true);
CREATE POLICY issue_venue ON migo_d2_scope.venue_admission TO club_d2_issuer USING(true);
CREATE POLICY inspect ON migo_session_store.verified_session FOR SELECT TO club_d2_issuer USING(true);
CREATE POLICY issue ON migo_session_store.verified_session FOR INSERT TO club_d2_issuer WITH CHECK(revoked_at IS NULL);
CREATE POLICY close ON migo_session_store.verified_session FOR UPDATE TO club_d2_issuer
    USING(revoked_at IS NULL) WITH CHECK(revoked_at IS NOT NULL);
CREATE POLICY inspect ON migo_session_store.membership_admission FOR SELECT TO club_d2_issuer USING(true);
CREATE POLICY issue ON migo_session_store.membership_admission FOR INSERT TO club_d2_issuer WITH CHECK(revoked_at IS NULL);
CREATE POLICY close ON migo_session_store.membership_admission FOR UPDATE TO club_d2_issuer
    USING(revoked_at IS NULL) WITH CHECK(revoked_at IS NOT NULL);
CREATE POLICY own_tenant ON migo_c1_read.tenant_state FOR SELECT TO club_runtime,club_play,club_login
    USING(tenant_id::text=current_setting('migo.tenant_id',true));
CREATE POLICY own_grant ON migo_c1_read.venue_grant FOR SELECT TO club_runtime,club_play,club_login
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
      AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY own_venue ON migo_d2_scope.venue_admission FOR SELECT TO club_runtime,club_play,club_login
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
      AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY own_admission ON migo_session_store.membership_admission FOR SELECT TO club_runtime,club_play,club_login
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
      AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY own_session ON migo_session_store.verified_session FOR SELECT TO club_runtime,club_play,club_login
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
      AND account_id::text=current_setting('migo.session_subject_id',true)
      AND (handle::text=current_setting('club.tariff_session',true)
        OR client_device::text=current_setting('club.client_device',true)));
