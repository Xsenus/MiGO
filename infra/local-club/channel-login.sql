-- Public login choices for the single LocalClub installation. The public
-- projection never includes a staff account, a session or change history.
CREATE FUNCTION club.valid_login_rules(rules text[]) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE SET search_path = pg_catalog AS $$
    SELECT cardinality(rules)<=8 AND coalesce(array_ndims(rules),1)=1
        AND cardinality(rules) = (
            SELECT count(DISTINCT split_part(v,'/',1)||'/'||split_part(v,'/',2))
            FROM unnest(rules) v
            WHERE v ~ '^(Max|Telegram)/(coach|admin|owner|finance)/(code|linked)$')
$$;
REVOKE ALL ON FUNCTION club.valid_login_rules(text[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.valid_login_rules(text[]) TO club_runtime;

CREATE TABLE club.channel_login (
    tenant int NOT NULL,
    tenant_id uuid NOT NULL,
    revision int NOT NULL CHECK (revision>0),
    rules text[] NOT NULL CHECK (club.valid_login_rules(rules)),
    session_id uuid, account_id uuid,
    changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,revision),
    FOREIGN KEY (tenant,tenant_id) REFERENCES migo_c1_read.tenant_state(tenant,tenant_id),
    FOREIGN KEY (tenant_id,session_id,account_id)
        REFERENCES migo_session_store.verified_session(tenant_id,session_id,account_id),
    CHECK ((revision=1 AND rules='{}' AND session_id IS NULL AND account_id IS NULL)
        OR (revision>1 AND session_id IS NOT NULL AND account_id IS NOT NULL))
);
INSERT INTO club.channel_login(tenant,tenant_id,revision,rules)
    SELECT tenant,tenant_id,1,'{}' FROM migo_c1_read.tenant_state;
ALTER TABLE club.channel_login ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.channel_login FORCE ROW LEVEL SECURITY;
REVOKE ALL ON club.channel_login FROM PUBLIC;
-- LocalClub's public staff entrance is fixed to tenant 1, just like /staff.
GRANT SELECT(tenant,revision,rules) ON club.channel_login TO club_runtime;
GRANT SELECT(tenant,revision) ON club.channel_login TO club_login;
CREATE POLICY local_login_options ON club.channel_login FOR SELECT TO club_runtime,club_login
    USING(tenant=1);
GRANT INSERT(tenant,tenant_id,revision,rules,session_id,account_id) ON club.channel_login TO club_runtime;
CREATE POLICY owner_login_options ON club.channel_login FOR INSERT TO club_runtime
    WITH CHECK(tenant=1 AND club.actor()='owner' AND club.staff_session_ok(true)
        AND tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true)
        AND EXISTS(SELECT FROM club.d2_binding() d
            WHERE (d.tenant_id,d.session_id,d.account_id)=(channel_login.tenant_id,channel_login.session_id,channel_login.account_id)));
