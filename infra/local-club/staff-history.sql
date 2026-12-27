-- Only for LocalClub. Policy belongs to the club, events to the admitted site.
-- Absence of policy is revision zero (owner only). Never grant the operational
-- roles SELECT on staff_event, shift_event, or the policy's author and session.
CREATE ROLE club_history_reader NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_history_reader;
GRANT SELECT ON club.access,club.staff_event,club.shift_event TO club_history_reader;
GRANT EXECUTE ON FUNCTION club.actor(),club.staff_id(),club.allowed(int,int),club.scoped(int,int),
    club.staff_session_ok(boolean),club.d2_binding() TO club_history_reader;

CREATE TABLE club.history_policy (
    tenant int NOT NULL,
    tenant_id uuid NOT NULL,
    revision int NOT NULL CHECK (revision>0),
    personal boolean NOT NULL,
    admin_shifts boolean NOT NULL,
    session_id uuid NOT NULL,
    account_id uuid NOT NULL REFERENCES club.d2_account(account_id),
    changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,revision),
    FOREIGN KEY (tenant,tenant_id) REFERENCES migo_c1_read.tenant_state(tenant,tenant_id),
    FOREIGN KEY (tenant_id,session_id)
        REFERENCES migo_session_store.verified_session(tenant_id,session_id)
);
ALTER TABLE club.history_policy ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.history_policy FORCE ROW LEVEL SECURITY;
REVOKE ALL ON club.history_policy FROM PUBLIC;
GRANT SELECT(tenant,tenant_id,revision,personal,admin_shifts) ON club.history_policy TO club_history_reader;
CREATE POLICY history_policy_read ON club.history_policy FOR SELECT TO club_history_reader
    USING (tenant::text=current_setting('club.tenant',true)
        AND tenant_id::text=current_setting('migo.tenant_id',true));
GRANT INSERT(tenant,tenant_id,revision,personal,admin_shifts,session_id,account_id)
    ON club.history_policy TO club_runtime;
CREATE POLICY history_policy_save ON club.history_policy FOR INSERT TO club_runtime
    WITH CHECK (tenant::text=current_setting('club.tenant',true) AND club.actor()='owner'
        AND club.staff_id()>0 AND club.staff_session_ok(true)
        AND tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true)
        AND EXISTS(SELECT FROM club.d2_binding() d
            WHERE (d.tenant_id,d.session_id,d.account_id)=(history_policy.tenant_id,history_policy.session_id,history_policy.account_id)));

CREATE FUNCTION club.history_options(t int,v int)
RETURNS TABLE(revision int,personal boolean,admin_shifts boolean)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT coalesce(p.revision,0),coalesce(p.personal,false),
           club.actor() IN ('owner','admin') AND coalesce(p.admin_shifts,false)
    FROM (SELECT 1) seed LEFT JOIN (
        SELECT h.revision,h.personal,h.admin_shifts FROM club.history_policy h
        WHERE h.tenant=t ORDER BY h.revision DESC LIMIT 1
    ) p ON true
    WHERE club.allowed(t,v) AND club.actor() IN ('owner','admin','finance','coach')
        AND club.staff_id()>0 AND club.staff_session_ok(false)
        AND EXISTS(SELECT FROM club.d2_binding() d
            WHERE d.tenant_id::text=current_setting('migo.tenant_id',true)
              AND d.account_id::text=current_setting('migo.session_subject_id',true))
$$;
ALTER FUNCTION club.history_options(int,int) OWNER TO club_history_reader;
REVOKE ALL ON FUNCTION club.history_options(int,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.history_options(int,int) TO club_runtime;

-- Separate cursors per assignment and event kind use the existing primary keys.
-- The extra row indicates another page. Only the owner sees the author's number.
CREATE FUNCTION club.staff_history(t int,v int,kind text,assignment text,person int,cursor_before int)
RETURNS TABLE(revision int,recorded_at timestamptz,changed_by int,enabled boolean,previous int[],hours int[])
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    WITH rights AS MATERIALIZED (
        SELECT club.actor()='owner' AS is_owner,
            p.personal AND assignment=club.actor() AND person=club.staff_id() AS own,
            p.admin_shifts AND club.actor()='admin' AS manages_shifts
        FROM club.history_options(t,v) p
    )
    (SELECT e.revision,e.recorded_at,CASE WHEN r.is_owner THEN e.changed_by END,
           e.enabled,NULL::int[],NULL::int[]
    FROM club.staff_event e CROSS JOIN rights r
    WHERE kind='access' AND (r.is_owner OR r.own)
        AND (e.tenant,e.venue,e.actor,e.staff_id)=(t,v,assignment,person)
        AND e.revision<cursor_before
    ORDER BY e.revision DESC LIMIT 13)
    UNION ALL
    (SELECT e.revision,e.recorded_at,CASE WHEN r.is_owner THEN e.changed_by END,
           NULL::boolean,e.previous,e.hours
    FROM club.shift_event e CROSS JOIN rights r
    WHERE kind='hours' AND assignment='coach' AND (r.is_owner OR r.own OR r.manages_shifts)
        AND (e.tenant,e.venue,e.staff_id)=(t,v,person) AND e.revision<cursor_before
    ORDER BY e.revision DESC LIMIT 13)
    ORDER BY revision DESC LIMIT 13
$$;
ALTER FUNCTION club.staff_history(int,int,text,text,int,int) OWNER TO club_history_reader;
REVOKE ALL ON FUNCTION club.staff_history(int,int,text,text,int,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.staff_history(int,int,text,text,int,int) TO club_runtime;
