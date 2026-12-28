-- LocalClub 5 only. Policy changes and past confirmations are append-only.
-- An actor may retire exactly one current version. Never delete the proof or
-- release a pending challenge on another device for use after disconnection.
ALTER TABLE migo_session_store.verified_session ADD UNIQUE(tenant_id,session_id,account_id);
CREATE TABLE club.channel_policy(
    tenant_id uuid NOT NULL REFERENCES migo_c1_read.tenant_state,
    revision int NOT NULL CHECK(revision>0), allowed boolean NOT NULL,
    changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    session_id uuid, account_id uuid,
    PRIMARY KEY(tenant_id,revision),
    FOREIGN KEY(tenant_id,session_id,account_id) REFERENCES migo_session_store.verified_session(tenant_id,session_id,account_id),
    CHECK((revision=1 AND allowed AND session_id IS NULL AND account_id IS NULL)
        OR (revision>1 AND session_id IS NOT NULL AND account_id IS NOT NULL))
);
INSERT INTO club.channel_policy(tenant_id,revision,allowed) SELECT tenant_id,1,true FROM migo_c1_read.tenant_state;
CREATE TABLE club.channel_removal(
    tenant_id uuid NOT NULL, account_id uuid NOT NULL, intent_id uuid NOT NULL,
    link_version uuid NOT NULL, linked_at timestamptz NOT NULL, removed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    session_id uuid NOT NULL, policy_revision int NOT NULL,
    PRIMARY KEY(tenant_id,account_id,intent_id),
    UNIQUE(tenant_id,account_id,link_version),
    FOREIGN KEY(tenant_id,account_id,intent_id) REFERENCES migo_channel.consumed,
    FOREIGN KEY(tenant_id,session_id,account_id) REFERENCES migo_session_store.verified_session(tenant_id,session_id,account_id),
    FOREIGN KEY(tenant_id,policy_revision) REFERENCES club.channel_policy
);
ALTER TABLE club.channel_policy ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.channel_policy FORCE ROW LEVEL SECURITY;
ALTER TABLE club.channel_removal ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.channel_removal FORCE ROW LEVEL SECURITY;
REVOKE ALL ON club.channel_policy,club.channel_removal FROM PUBLIC;

CREATE ROLE club_channel_guard NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club,migo_channel TO club_channel_guard;
GRANT EXECUTE ON FUNCTION club.d2_binding(),club.staff_session_ok(boolean) TO club_channel_guard;
GRANT SELECT(tenant_id,revision,allowed) ON club.channel_policy TO club_login,club_runtime,club_channel_guard;
CREATE POLICY scoped_channel_policy ON club.channel_policy FOR SELECT TO club_login,club_runtime,club_channel_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true) AND club.staff_session_ok(false));
GRANT INSERT(tenant_id,revision,allowed,session_id,account_id) ON club.channel_policy TO club_runtime;
CREATE POLICY owner_channel_policy ON club.channel_policy FOR INSERT TO club_runtime
    WITH CHECK(club.actor()='owner' AND club.staff_session_ok(true)
        AND tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true)
        AND EXISTS(SELECT FROM club.d2_binding() d
            WHERE (d.tenant_id,d.session_id,d.account_id)=(channel_policy.tenant_id,channel_policy.session_id,channel_policy.account_id)));

GRANT SELECT,DELETE ON migo_channel.binding TO club_channel_guard;
GRANT SELECT ON migo_channel.intent TO club_channel_guard;
GRANT SELECT(tenant_id,account_id,intent_id) ON migo_channel.consumed,migo_channel.withdrawal TO club_channel_guard;
GRANT INSERT(tenant_id,account_id,intent_id) ON migo_channel.withdrawal TO club_channel_guard;
GRANT INSERT ON club.channel_removal TO club_channel_guard;
ALTER POLICY confirmed_status ON migo_channel.binding TO club_tariff_guard,club_channel_guard;
ALTER POLICY pending_status ON migo_channel.intent TO club_tariff_guard,club_channel_guard;
ALTER POLICY claimed_status ON migo_channel.consumed TO club_tariff_guard,club_channel_guard;
ALTER POLICY cancelled_status ON migo_channel.withdrawal TO club_tariff_guard,club_channel_guard;
CREATE POLICY retire_binding ON migo_channel.binding FOR DELETE TO club_channel_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY log_removal ON club.channel_removal FOR INSERT TO club_channel_guard
    WITH CHECK(tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY retire_prior_intents ON migo_channel.withdrawal FOR INSERT TO club_channel_guard
    WITH CHECK(tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true));

-- The private issuer has checked the personal code against the assignment,
-- including the sealed primary credential in an offline group. The normal D2
-- admission and its row locks remain in this same transaction through commit.
CREATE FUNCTION club.remove_channel(channel text,expected uuid,policy_version int) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    device record;
    prior record;
    latest record;
BEGIN
    SELECT d.tenant_id,d.account_id,d.session_id INTO STRICT device FROM club.d2_binding() d;
    PERFORM pg_advisory_xact_lock_shared(hashtextextended('club:channel-policy:'||device.tenant_id::text,0));
    PERFORM pg_advisory_xact_lock(hashtextextended('club:channels:'||device.tenant_id::text,0));
    SELECT revision,allowed INTO latest FROM club.channel_policy
        WHERE tenant_id=device.tenant_id ORDER BY revision DESC LIMIT 1;
    IF NOT FOUND OR NOT latest.allowed OR latest.revision IS DISTINCT FROM policy_version
        OR NOT club.staff_session_ok(false) THEN RETURN false; END IF;
    DELETE FROM migo_channel.binding
        WHERE tenant_id=device.tenant_id AND account_id=device.account_id
          AND provider=channel AND link_version=expected
        RETURNING * INTO prior;
    IF NOT FOUND THEN RETURN false; END IF;
    INSERT INTO club.channel_removal(tenant_id,account_id,intent_id,link_version,linked_at,session_id,policy_revision)
        VALUES(prior.tenant_id,prior.account_id,prior.intent_id,prior.link_version,prior.linked_at,
            device.session_id,latest.revision);
    INSERT INTO migo_channel.withdrawal(tenant_id,account_id,intent_id)
        SELECT i.tenant_id,i.account_id,i.intent_id FROM migo_channel.intent i
        WHERE i.tenant_id=prior.tenant_id AND i.account_id=prior.account_id
          AND i.provider=prior.provider AND i.installation_id=prior.installation_id
          AND i.expires_at>clock_timestamp()
          AND NOT EXISTS(SELECT FROM migo_channel.consumed c
              WHERE (c.tenant_id,c.account_id,c.intent_id)=(i.tenant_id,i.account_id,i.intent_id))
        ON CONFLICT DO NOTHING;
    RETURN true;
END $$;
ALTER FUNCTION club.remove_channel(text,uuid,int) OWNER TO club_channel_guard;
REVOKE ALL ON FUNCTION club.remove_channel(text,uuid,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.remove_channel(text,uuid,int) TO club_login;
