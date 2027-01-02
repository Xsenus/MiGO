-- Synthetic D2 staff clubs only. Do not expand the worker or browser roles.
CREATE ROLE club_notice_review NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_notice_review;
GRANT SELECT(tenant,venue,actor,enabled,archived) ON club.access TO club_notice_review;
GRANT EXECUTE ON FUNCTION club.actor(),club.staff_id(),club.allowed(int,int),club.scoped(int,int),
    club.staff_session_ok(boolean),club.d2_binding(),club.delivery_version(int,int,text) TO club_notice_review;

CREATE TABLE club.notice_policy (
    tenant int NOT NULL, tenant_id uuid NOT NULL, revision int NOT NULL CHECK(revision>0),
    admin boolean NOT NULL, account_id uuid NOT NULL REFERENCES club.d2_account(account_id),
    session_id uuid NOT NULL, changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,revision),
    FOREIGN KEY(tenant,tenant_id) REFERENCES migo_c1_read.tenant_state(tenant,tenant_id),
    FOREIGN KEY(tenant_id,session_id) REFERENCES migo_session_store.verified_session(tenant_id,session_id)
);
ALTER TABLE club.notice_policy ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.notice_policy FORCE ROW LEVEL SECURITY;
GRANT SELECT(tenant,tenant_id,revision,admin),INSERT(tenant,tenant_id,revision,admin,account_id,session_id)
    ON club.notice_policy TO club_notice_review;
CREATE POLICY notice_policy_read ON club.notice_policy FOR SELECT TO club_notice_review
    USING (tenant::text=current_setting('club.tenant',true) AND tenant_id::text=current_setting('migo.tenant_id',true));
CREATE POLICY notice_policy_write ON club.notice_policy FOR INSERT TO club_notice_review
    WITH CHECK (tenant::text=current_setting('club.tenant',true) AND club.actor()='owner'
        AND tenant_id::text=current_setting('migo.tenant_id',true) AND club.staff_id()>0 AND club.staff_session_ok(true)
        AND EXISTS(SELECT FROM club.d2_binding() d WHERE (d.tenant_id,d.session_id,d.account_id)=
                   (notice_policy.tenant_id,notice_policy.session_id,notice_policy.account_id)));

CREATE TABLE club.notice_repeat (
    tenant int NOT NULL, venue int NOT NULL, event_id uuid NOT NULL, rule int NOT NULL CHECK(rule>=0),
    actor text NOT NULL CHECK(actor IN ('owner','admin')), staff_id int NOT NULL CHECK(staff_id>0),
    tenant_id uuid NOT NULL, account_id uuid NOT NULL REFERENCES club.d2_account(account_id),
    session_id uuid NOT NULL, repeated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,event_id),
    FOREIGN KEY(tenant,venue,event_id) REFERENCES club.inbox(tenant,venue,id),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id),
    FOREIGN KEY(tenant,tenant_id) REFERENCES migo_c1_read.tenant_state(tenant,tenant_id),
    FOREIGN KEY(tenant_id,session_id) REFERENCES migo_session_store.verified_session(tenant_id,session_id)
);
ALTER TABLE club.notice_repeat ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.notice_repeat FORCE ROW LEVEL SECURITY;
GRANT SELECT(tenant,venue,event_id,rule,actor,staff_id,repeated_at),
      INSERT(tenant,venue,event_id,rule,actor,staff_id,tenant_id,account_id,session_id)
    ON club.notice_repeat TO club_notice_review;
CREATE POLICY notice_repeat_read ON club.notice_repeat FOR SELECT TO club_notice_review
    USING (club.scoped(tenant,venue) AND tenant_id::text=current_setting('migo.tenant_id',true));
CREATE POLICY notice_repeat_write ON club.notice_repeat FOR INSERT TO club_notice_review
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id()
        AND tenant_id::text=current_setting('migo.tenant_id',true)
        AND EXISTS(SELECT FROM club.d2_binding() d WHERE (d.tenant_id,d.session_id,d.account_id)=
                   (notice_repeat.tenant_id,notice_repeat.session_id,notice_repeat.account_id)));

-- The original worker state, channel decisions and attempts stay immutable on this path.
GRANT SELECT(tenant,venue,id,recipient,kind,starts,court,created,expires,state,attempts)
    ON club.outbox TO club_notice_review;
CREATE POLICY exhausted ON club.outbox FOR SELECT TO club_notice_review
    USING (club.scoped(tenant,venue) AND state='dead' AND attempts=4);
CREATE INDEX notice_exhausted ON club.outbox(tenant,venue,created DESC,id DESC)
    WHERE state='dead' AND attempts=4;
CREATE INDEX notice_lookup ON club.outbox(tenant,venue,
    encode(sha256(int4send(tenant)||int4send(venue)||uuid_send(id)),'hex'))
    WHERE state='dead' AND attempts=4;
GRANT SELECT,INSERT ON club.inbox TO club_notice_review;
CREATE POLICY notice_match ON club.inbox FOR SELECT TO club_notice_review USING(club.scoped(tenant,venue));
CREATE POLICY notice_restore ON club.inbox FOR INSERT TO club_notice_review
    WITH CHECK (club.allowed(tenant,venue) AND (expires IS NULL OR expires>clock_timestamp()) AND EXISTS(
        SELECT FROM club.outbox q WHERE (q.tenant,q.venue,q.id)=(inbox.tenant,inbox.venue,inbox.id)
        AND (q.recipient,q.kind,q.starts,q.court,q.created,q.expires) IS NOT DISTINCT FROM
            (inbox.recipient,inbox.kind,inbox.starts,inbox.court,inbox.created,inbox.expires)));

-- Lock an enabled assignment as well as the site grant for a shared administrator inbox.
GRANT SELECT(tenant,venue,actor,staff_id,enabled),UPDATE(enabled) ON club.staff_assignment TO club_notice_review;
CREATE POLICY notice_admin_visible ON club.staff_assignment FOR SELECT TO club_notice_review
    USING (club.scoped(tenant,venue) AND actor='admin' AND enabled AND staff_id>0);
CREATE POLICY notice_admin_lock ON club.staff_assignment FOR UPDATE TO club_notice_review
    USING (club.scoped(tenant,venue) AND actor='admin' AND enabled AND staff_id>0) WITH CHECK(false);

CREATE FUNCTION club.notice_rights(t int,v int)
RETURNS TABLE(revision int,admin boolean,permitted boolean)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT coalesce(p.revision,0),coalesce(p.admin,false),club.actor()='owner' OR coalesce(p.admin,false)
    FROM (SELECT 1) seed LEFT JOIN (
        SELECT h.revision,h.admin FROM club.notice_policy h WHERE h.tenant=t ORDER BY h.revision DESC LIMIT 1
    ) p ON true
    WHERE club.allowed(t,v) AND club.actor() IN ('owner','admin') AND club.staff_id()>0
      AND club.staff_session_ok(club.actor()='owner')
      AND EXISTS(SELECT FROM club.d2_binding() d
          WHERE d.tenant_id::text=current_setting('migo.tenant_id',true)
          AND d.account_id::text=current_setting('migo.session_subject_id',true))
$$;
ALTER FUNCTION club.notice_rights(int,int) OWNER TO club_notice_review;
REVOKE ALL ON FUNCTION club.notice_rights(int,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.notice_rights(int,int) TO club_runtime;

CREATE FUNCTION club.notice_allow(t int,v int,prior int,enabled boolean) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
BEGIN
    IF club.actor()<>'owner' OR enabled IS NULL THEN RETURN false; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('club:notice:'||t,0));
    INSERT INTO club.notice_policy(tenant,tenant_id,revision,admin,account_id,session_id)
    SELECT t,d.tenant_id,prior+1,enabled,d.account_id,d.session_id
    FROM club.notice_rights(t,v) r CROSS JOIN club.d2_binding() d
    WHERE r.permitted AND r.revision=prior AND r.admin<>enabled;
    RETURN FOUND;
END $$;
ALTER FUNCTION club.notice_allow(int,int,int,boolean) OWNER TO club_notice_review;
REVOKE ALL ON FUNCTION club.notice_allow(int,int,int,boolean) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.notice_allow(int,int,int,boolean) TO club_runtime;

CREATE FUNCTION club.notice_recipient(t int,v int,party text) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY INVOKER SET search_path = pg_catalog,pg_temp AS $$
    SELECT club.delivery_version(t,v,party) IS NOT NULL AND
        (party<>'admin' OR EXISTS(SELECT FROM club.staff_assignment a
            WHERE (a.tenant,a.venue,a.actor)=(t,v,'admin') AND a.enabled AND a.staff_id>0
            ORDER BY a.staff_id LIMIT 1 FOR SHARE))
$$;
ALTER FUNCTION club.notice_recipient(int,int,text) OWNER TO club_notice_review;
REVOKE ALL ON FUNCTION club.notice_recipient(int,int,text) FROM PUBLIC;

CREATE FUNCTION club.notice_cases(t int,v int,policy_version int,prior text,focus_key text)
RETURNS TABLE(handle text,recipient text,kind text,starts timestamptz,court int,created timestamptz,
    expires timestamptz,status text,by_role text,own boolean,repeated_at timestamptz)
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    earlier timestamptz;
    tie uuid;
BEGIN
    PERFORM pg_advisory_xact_lock_shared(hashtextextended('club:notice:'||t,0));
    IF NOT EXISTS(SELECT FROM club.notice_rights(t,v) p WHERE p.permitted AND p.revision=policy_version)
    THEN RETURN; END IF;
    IF prior IS NOT NULL THEN
        SELECT q.created,q.id INTO earlier,tie FROM club.outbox q WHERE q.tenant=t AND q.venue=v
            AND encode(sha256(int4send(q.tenant)||int4send(q.venue)||uuid_send(q.id)),'hex')=prior;
        IF NOT FOUND THEN RAISE EXCEPTION 'Notice page changed' USING ERRCODE='40001'; END IF;
    END IF;
    RETURN QUERY
        WITH page AS MATERIALIZED (
            SELECT q.tenant,q.venue,q.id,q.recipient,q.kind,q.starts,q.court,q.created,q.expires
            FROM club.outbox q WHERE q.tenant=t AND q.venue=v AND q.state='dead' AND q.attempts=4
                AND (prior IS NULL OR (q.created,q.id)<(earlier,tie))
                AND (focus_key IS NULL OR encode(sha256(int4send(q.tenant)||int4send(q.venue)||uuid_send(q.id)),'hex')=focus_key)
            ORDER BY q.created DESC,q.id DESC LIMIT 11
        )
        SELECT encode(sha256(int4send(q.tenant)||int4send(q.venue)||uuid_send(q.id)),'hex'),q.recipient,q.kind,q.starts,q.court,q.created,q.expires,
            CASE WHEN i.id IS NOT NULL THEN
                CASE WHEN (i.recipient,i.kind,i.starts,i.court,i.created,i.expires) IS DISTINCT FROM
                          (q.recipient,q.kind,q.starts,q.court,q.created,q.expires) THEN 'different'
                     WHEN a.event_id IS NOT NULL THEN 'repeated' ELSE 'present' END
                WHEN q.expires<=clock_timestamp() THEN 'expired'
                WHEN NOT club.notice_recipient(t,v,q.recipient) THEN 'blocked'
                WHEN q.expires<=clock_timestamp() THEN 'expired'
                ELSE 'absent' END,
            a.actor,coalesce(a.actor=club.actor() AND a.staff_id=club.staff_id(),false),a.repeated_at
        FROM page q LEFT JOIN club.inbox i ON (i.tenant,i.venue,i.id)=(t,v,q.id)
        LEFT JOIN club.notice_repeat a ON (a.tenant,a.venue,a.event_id)=(t,v,q.id)
        ORDER BY q.created DESC,q.id DESC;
END $$;
ALTER FUNCTION club.notice_cases(int,int,int,text,text) OWNER TO club_notice_review;
REVOKE ALL ON FUNCTION club.notice_cases(int,int,int,text,text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.notice_cases(int,int,int,text,text) TO club_runtime;

-- There is no state reset or fifth automatic claim. The immutable audit row and the
-- exact original inbox message either both commit or both roll back.
CREATE FUNCTION club.notice_retry(t int,v int,policy_version int,focus_key text)
RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    item record;
BEGIN
    PERFORM pg_advisory_xact_lock_shared(hashtextextended('club:notice:'||t,0));
    IF NOT EXISTS(SELECT FROM club.notice_rights(t,v) p WHERE p.permitted AND p.revision=policy_version)
    THEN RETURN false; END IF;
    SELECT q.id,q.recipient,q.kind,q.starts,q.court,q.created,q.expires INTO item FROM club.outbox q
    WHERE q.tenant=t AND q.venue=v AND q.state='dead' AND q.attempts=4
        AND encode(sha256(int4send(q.tenant)||int4send(q.venue)||uuid_send(q.id)),'hex')=focus_key;
    IF NOT FOUND THEN RETURN false; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('club:notice:repeat:'||item.id,0));
    IF EXISTS (SELECT FROM club.inbox i WHERE (i.tenant,i.venue,i.id)=(t,v,item.id))
        OR NOT club.notice_recipient(t,v,item.recipient)
        OR item.expires<=clock_timestamp()
    THEN RETURN false; END IF;
    INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
    SELECT t,v,item.id,item.recipient,item.kind,item.starts,item.court,item.created,item.expires
    WHERE (item.expires IS NULL OR item.expires>clock_timestamp()) ON CONFLICT DO NOTHING;
    IF NOT FOUND THEN RETURN false; END IF;
    INSERT INTO club.notice_repeat(tenant,venue,event_id,rule,actor,staff_id,tenant_id,account_id,session_id)
    SELECT t,v,item.id,policy_version,club.actor(),club.staff_id(),d.tenant_id,d.account_id,d.session_id
    FROM club.d2_binding() d;
    IF NOT FOUND OR item.expires<=clock_timestamp() THEN
        RAISE EXCEPTION 'Notice changed' USING ERRCODE='40001';
    END IF;
    RETURN true;
END $$;
ALTER FUNCTION club.notice_retry(int,int,int,text) OWNER TO club_notice_review;
REVOKE ALL ON FUNCTION club.notice_retry(int,int,int,text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.notice_retry(int,int,int,text) TO club_runtime;
