-- LocalClub 5 only. A tenant explicitly opts in independently of sign-in and removal.
CREATE TABLE club.recovery_policy(
    tenant_id uuid NOT NULL REFERENCES migo_c1_read.tenant_state,
    revision int NOT NULL CHECK(revision>0), allowed boolean NOT NULL,
    changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    session_id uuid, account_id uuid,
    PRIMARY KEY(tenant_id,revision),
    FOREIGN KEY(tenant_id,session_id,account_id) REFERENCES migo_session_store.verified_session(tenant_id,session_id,account_id),
    CHECK((revision=1 AND NOT allowed AND session_id IS NULL AND account_id IS NULL)
        OR (revision>1 AND session_id IS NOT NULL AND account_id IS NOT NULL))
);
INSERT INTO club.recovery_policy(tenant_id,revision,allowed) SELECT tenant_id,1,false FROM migo_c1_read.tenant_state;
ALTER TABLE club.recovery_policy ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.recovery_policy FORCE ROW LEVEL SECURITY;

-- Rebuild the private projection of offline groups at each restart. No HTTP
-- role can set the primary account, enumerate a group or change its members.
CREATE TABLE club.recovery_group(
    tenant int NOT NULL CHECK(tenant=1), venue int NOT NULL CHECK(venue=1),
    account_id uuid NOT NULL, leader uuid NOT NULL,
    PRIMARY KEY(tenant,venue,account_id),
    FOREIGN KEY(tenant,venue,account_id) REFERENCES club.staff_account,
    FOREIGN KEY(tenant,venue,leader) REFERENCES club.staff_account
);
ALTER TABLE club.recovery_group ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.recovery_group FORCE ROW LEVEL SECURITY;
GRANT INSERT,DELETE ON club.recovery_group TO club_restart;
CREATE POLICY recovery_refresh ON club.recovery_group FOR DELETE TO club_restart USING(true);
CREATE POLICY recovery_load ON club.recovery_group FOR INSERT TO club_restart WITH CHECK(tenant=1 AND venue=1);

ALTER TABLE club.staff_code_change ADD COLUMN recovery_provider text CHECK(recovery_provider IN ('Max','Telegram'));
CREATE ROLE club_recovery_guard NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_recovery_guard;
GRANT EXECUTE ON FUNCTION club.scoped(int,int),club.actor(),club.staff_session_ok(boolean),
    club.d2_binding(),club.link_status() TO club_recovery_guard;
GRANT SELECT(tenant_id,revision,allowed) ON club.recovery_policy TO club_login,club_recovery_guard;
CREATE POLICY recovery_read ON club.recovery_policy FOR SELECT TO club_login,club_recovery_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true) AND club.staff_session_ok(false));
GRANT INSERT(tenant_id,revision,allowed,session_id,account_id) ON club.recovery_policy TO club_login;
CREATE POLICY recovery_owner ON club.recovery_policy FOR INSERT TO club_login
    WITH CHECK(club.actor()='owner' AND club.staff_session_ok(true)
        AND tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true)
        AND EXISTS(SELECT FROM club.d2_binding() d
            WHERE (d.tenant_id,d.session_id,d.account_id)=(recovery_policy.tenant_id,recovery_policy.session_id,recovery_policy.account_id)));

GRANT SELECT ON club.recovery_group TO club_recovery_guard;
GRANT SELECT(tenant,venue,actor,staff_id,account_id,identity_id) ON club.staff_account TO club_recovery_guard;
GRANT SELECT(tenant,venue,actor,staff_id,display_name,enabled,revision),UPDATE(revision)
    ON club.staff_assignment TO club_recovery_guard;
GRANT SELECT(tenant,venue,identity_id,code_revision),UPDATE(digest,code_revision)
    ON club.staff_identity TO club_recovery_guard;
GRANT SELECT(tenant,venue,actor,staff_id,revoked_at),UPDATE(revoked_at)
    ON club.tariff_session TO club_recovery_guard;
GRANT INSERT ON club.staff_code_change TO club_recovery_guard;
CREATE POLICY recovery_groups ON club.recovery_group FOR SELECT TO club_recovery_guard USING(club.scoped(tenant,venue));
CREATE POLICY recovery_accounts ON club.staff_account FOR SELECT TO club_recovery_guard USING(club.scoped(tenant,venue));
CREATE POLICY recovery_roles ON club.staff_assignment FOR SELECT TO club_recovery_guard USING(club.scoped(tenant,venue));
CREATE POLICY recovery_hold ON club.staff_assignment FOR UPDATE TO club_recovery_guard
    USING(club.scoped(tenant,venue)) WITH CHECK(false);
CREATE POLICY recovery_subject ON club.staff_identity FOR SELECT TO club_recovery_guard USING(club.scoped(tenant,venue));
CREATE POLICY recovery_digest ON club.staff_identity FOR UPDATE TO club_recovery_guard
    USING(club.scoped(tenant,venue)) WITH CHECK(club.scoped(tenant,venue));
CREATE POLICY recovery_sessions ON club.tariff_session FOR SELECT TO club_recovery_guard
    USING(club.scoped(tenant,venue) AND staff_id>0);
CREATE POLICY recovery_end ON club.tariff_session FOR UPDATE TO club_recovery_guard
    USING(club.scoped(tenant,venue) AND staff_id>0 AND revoked_at IS NULL) WITH CHECK(revoked_at IS NOT NULL);
CREATE POLICY recovery_audit ON club.staff_code_change FOR INSERT TO club_recovery_guard
    WITH CHECK(club.scoped(tenant,venue) AND recovery_provider IS NOT NULL
        AND operator_account::text=current_setting('migo.session_subject_id',true));

-- Resolve only the source session's identity, including paused roles.
CREATE FUNCTION club.recovery_roles()
RETURNS TABLE(role_name text,member int,account uuid,label text,enabled boolean,revision int,stamp uuid,primary_code boolean)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    WITH origin AS (
        SELECT a.tenant,a.venue,a.identity_id,g.leader
        FROM club.d2_binding() d JOIN club.staff_account a USING(account_id)
        LEFT JOIN club.recovery_group g USING(tenant,venue,account_id)
        WHERE d.tenant_id::text=current_setting('migo.tenant_id',true)
          AND d.account_id::text=current_setting('migo.session_subject_id',true)
          AND a.actor=club.actor() AND a.actor<>'owner' AND club.staff_session_ok(false)
    )
    SELECT a.actor,a.staff_id,a.account_id,r.display_name,r.enabled,r.revision,i.code_revision,
           o.leader IS NULL OR a.account_id=o.leader
    FROM origin o JOIN club.staff_account a USING(tenant,venue)
    JOIN club.staff_identity i ON (i.tenant,i.venue,i.identity_id)=(a.tenant,a.venue,a.identity_id)
    JOIN club.staff_assignment r ON (r.tenant,r.venue,r.actor,r.staff_id)=(a.tenant,a.venue,a.actor,a.staff_id)
    WHERE (o.leader IS NULL AND o.identity_id=a.identity_id) OR EXISTS (
        SELECT FROM club.recovery_group g WHERE (g.tenant,g.venue,g.account_id,g.leader)=(a.tenant,a.venue,a.account_id,o.leader))
    ORDER BY a.actor COLLATE "C" FOR SHARE OF r
$$;
ALTER FUNCTION club.recovery_roles() OWNER TO club_recovery_guard;
REVOKE ALL ON FUNCTION club.recovery_roles() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.recovery_roles() TO club_login;

-- Only the private issuer, after a fresh purpose-specific confirmation.
-- No principal, member list or target account is accepted as an argument.
CREATE FUNCTION club.recover_code(channel text,version uuid,policy int,prior uuid,deadline timestamptz,replacement bytea)
RETURNS boolean STRICT LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    author uuid;
    principal uuid;
    members uuid[];
    changed club.staff_identity%ROWTYPE;
BEGIN
    SELECT d.account_id INTO author FROM club.d2_binding() d
        WHERE d.tenant_id::text=current_setting('migo.tenant_id',true)
            AND d.account_id::text=current_setting('migo.session_subject_id',true);
    SELECT array_agg(r.account ORDER BY r.role_name),
        (array_agg(r.account) FILTER(WHERE r.primary_code AND r.stamp=prior))[1]
        INTO members,principal FROM club.recovery_roles() r
        HAVING bool_and(r.role_name<>'owner') AND count(DISTINCT r.role_name)=count(*);
    IF principal IS NULL OR author IS NULL OR NOT (author=ANY(members)) OR cardinality(members) NOT BETWEEN 1 AND 4
        OR octet_length(replacement)<>32 OR NOT EXISTS (
            SELECT FROM club.link_status() l WHERE l.provider=channel AND l.confirmed AND l.link_version=version)
        OR (SELECT p.revision=policy AND p.allowed FROM club.recovery_policy p ORDER BY p.revision DESC LIMIT 1) IS NOT TRUE
        OR NOT club.staff_session_ok(false) OR clock_timestamp()>=deadline
    THEN RETURN false; END IF;
    UPDATE club.staff_identity i SET digest=replacement,code_revision=gen_random_uuid()
    FROM club.staff_account a WHERE (a.tenant,a.venue,a.identity_id)=(i.tenant,i.venue,i.identity_id)
        AND a.account_id=principal AND i.code_revision=prior
    RETURNING i.tenant,i.venue,i.identity_id INTO changed.tenant,changed.venue,changed.identity_id;
    IF NOT FOUND THEN RETURN false; END IF;
    INSERT INTO club.staff_code_change(tenant,venue,identity_id,prior_revision,operator_account,subjects,recovery_provider)
        VALUES(changed.tenant,changed.venue,changed.identity_id,prior,author,members,channel);
    UPDATE club.tariff_session s SET revoked_at=clock_timestamp()
    FROM club.staff_account a WHERE (s.tenant,s.venue,s.actor,s.staff_id)=(a.tenant,a.venue,a.actor,a.staff_id)
        AND a.account_id=ANY(members) AND s.revoked_at IS NULL;
    RETURN clock_timestamp()<deadline;
END $$;
ALTER FUNCTION club.recover_code(text,uuid,int,uuid,timestamptz,bytea) OWNER TO club_recovery_guard;
REVOKE ALL ON FUNCTION club.recover_code(text,uuid,int,uuid,timestamptz,bytea) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.recover_code(text,uuid,int,uuid,timestamptz,bytea) TO club_login;
