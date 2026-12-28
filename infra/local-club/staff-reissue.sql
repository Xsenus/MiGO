-- LocalClub only. Only a verified owner can review the exact assignments.
-- The identity key stays stable when the credential is replaced.
ALTER TABLE club.staff_identity ADD COLUMN code_revision uuid NOT NULL DEFAULT gen_random_uuid();
CREATE TABLE club.staff_code_change (
    tenant int NOT NULL, venue int NOT NULL, identity_id uuid NOT NULL, prior_revision uuid NOT NULL,
    operator_account uuid NOT NULL, changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    subjects uuid[] NOT NULL CHECK(cardinality(subjects) BETWEEN 1 AND 4),
    PRIMARY KEY (tenant,venue,identity_id,prior_revision),
    FOREIGN KEY (tenant,venue,identity_id) REFERENCES club.staff_identity,
    FOREIGN KEY (tenant,venue,operator_account) REFERENCES club.staff_account
);
ALTER TABLE club.staff_code_change ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.staff_code_change FORCE ROW LEVEL SECURITY;
CREATE ROLE club_reissue_guard NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_reissue_guard;
GRANT EXECUTE ON FUNCTION club.scoped(int,int),club.actor(),club.staff_id(),club.staff_session_ok(boolean),
    club.d2_binding() TO club_reissue_guard;
GRANT SELECT(tenant,venue,actor,staff_id,account_id,identity_id) ON club.staff_account TO club_reissue_guard;
GRANT SELECT(tenant,venue,actor,staff_id,display_name,enabled,revision),UPDATE(revision)
    ON club.staff_assignment TO club_reissue_guard;
GRANT SELECT(tenant,venue,identity_id,code_revision),UPDATE(digest,code_revision)
    ON club.staff_identity TO club_reissue_guard;
GRANT SELECT(tenant,venue,actor,staff_id,revoked_at),UPDATE(revoked_at)
    ON club.tariff_session TO club_reissue_guard;
GRANT INSERT ON club.staff_code_change TO club_reissue_guard;
CREATE POLICY reissue_accounts ON club.staff_account FOR SELECT TO club_reissue_guard
    USING (club.scoped(tenant,venue) AND club.actor()='owner');
CREATE POLICY reissue_roles ON club.staff_assignment FOR SELECT TO club_reissue_guard
    USING (club.scoped(tenant,venue) AND club.actor()='owner');
-- Only lock assignments, never change their status or revisions.
CREATE POLICY reissue_hold ON club.staff_assignment FOR UPDATE TO club_reissue_guard
    USING (club.scoped(tenant,venue) AND club.actor()='owner') WITH CHECK(false);
CREATE POLICY reissue_subject ON club.staff_identity FOR SELECT TO club_reissue_guard
    USING (club.scoped(tenant,venue) AND club.actor()='owner');
CREATE POLICY reissue_digest ON club.staff_identity FOR UPDATE TO club_reissue_guard
    USING (club.scoped(tenant,venue) AND club.actor()='owner') WITH CHECK(club.scoped(tenant,venue));
CREATE POLICY reissue_sessions ON club.tariff_session FOR SELECT TO club_reissue_guard
    USING (club.scoped(tenant,venue) AND club.actor()='owner' AND staff_id>0);
CREATE POLICY reissue_end ON club.tariff_session FOR UPDATE TO club_reissue_guard
    USING (club.scoped(tenant,venue) AND club.actor()='owner' AND staff_id>0 AND revoked_at IS NULL)
    WITH CHECK(revoked_at IS NOT NULL);
CREATE POLICY reissue_audit ON club.staff_code_change FOR INSERT TO club_reissue_guard
    WITH CHECK(club.scoped(tenant,venue) AND club.actor()='owner'
        AND operator_account::text=current_setting('migo.session_subject_id',true));

CREATE FUNCTION club.reissue_roles(wanted text, person int)
RETURNS TABLE(role_name text,member int,account uuid,label text,enabled boolean,revision int,stamp uuid)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT a.actor,a.staff_id,a.account_id,r.display_name,r.enabled,r.revision,i.code_revision
    FROM club.staff_account origin JOIN club.staff_account a USING(tenant,venue,identity_id)
    JOIN club.staff_identity i USING(tenant,venue,identity_id)
    JOIN club.staff_assignment r ON (r.tenant,r.venue,r.actor,r.staff_id)=(a.tenant,a.venue,a.actor,a.staff_id)
    WHERE origin.actor=wanted AND origin.staff_id=person AND (SELECT club.staff_session_ok(true))
        AND EXISTS (SELECT FROM club.d2_binding() d
            WHERE d.tenant_id::text=current_setting('migo.tenant_id',true)
              AND d.account_id::text=current_setting('migo.session_subject_id',true))
    ORDER BY a.actor COLLATE "C" FOR SHARE OF r
$$;
ALTER FUNCTION club.reissue_roles(text,int) OWNER TO club_reissue_guard;
REVOKE ALL ON FUNCTION club.reissue_roles(text,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.reissue_roles(text,int) TO club_login;

-- Linked legacy credentials are resolved from the launcher's immutable roster.
-- The API supplies exactly those subjects, never a caller-provided list.
CREATE FUNCTION club.reissue_code(principal uuid,prior uuid,members uuid[],replacement bytea)
RETURNS boolean STRICT LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    author uuid;
    changed club.staff_identity%ROWTYPE;
BEGIN
    SELECT d.account_id INTO author FROM club.d2_binding() d
        WHERE d.tenant_id::text=current_setting('migo.tenant_id',true)
            AND d.account_id::text=current_setting('migo.session_subject_id',true);
    IF author IS NULL OR club.actor()<>'owner' OR NOT club.staff_session_ok(true)
        OR NOT (principal=ANY(members)) OR author=ANY(members) OR octet_length(replacement)<>32
        OR cardinality(members) NOT BETWEEN 1 AND 4
        OR (SELECT count(DISTINCT actor) FROM club.staff_account WHERE account_id=ANY(members))<>cardinality(members)
        OR EXISTS (SELECT FROM club.staff_account a
            JOIN club.staff_account b USING(tenant,venue,identity_id)
            WHERE a.account_id=ANY(members) AND (b.actor='owner' OR NOT b.account_id=ANY(members)))
    THEN RETURN false; END IF;
    UPDATE club.staff_identity i SET digest=replacement,code_revision=gen_random_uuid()
    FROM club.staff_account a WHERE (a.tenant,a.venue,a.identity_id)=(i.tenant,i.venue,i.identity_id)
        AND a.account_id=principal AND i.code_revision=prior
    RETURNING i.tenant,i.venue,i.identity_id INTO changed.tenant,changed.venue,changed.identity_id;
    IF NOT FOUND THEN RETURN false; END IF;
    UPDATE club.tariff_session s SET revoked_at=clock_timestamp()
    FROM club.staff_account a WHERE (s.tenant,s.venue,s.actor,s.staff_id)=(a.tenant,a.venue,a.actor,a.staff_id)
        AND a.account_id=ANY(members) AND s.revoked_at IS NULL;
    INSERT INTO club.staff_code_change(tenant,venue,identity_id,prior_revision,operator_account,subjects)
        VALUES(changed.tenant,changed.venue,changed.identity_id,prior,author,members);
    RETURN true;
END $$;
ALTER FUNCTION club.reissue_code(uuid,uuid,uuid[],bytea) OWNER TO club_reissue_guard;
REVOKE ALL ON FUNCTION club.reissue_code(uuid,uuid,uuid[],bytea) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.reissue_code(uuid,uuid,uuid[],bytea) TO club_login;
