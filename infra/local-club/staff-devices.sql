-- LocalClub. A display reference is random and independent of the private
-- browser handle, page token and D2 session id. Never return those to the UI.
ALTER TABLE club.tariff_session
    ADD COLUMN device_ref uuid NOT NULL DEFAULT gen_random_uuid(),
    ADD COLUMN opened_via text CHECK(opened_via IN ('code','Max','Telegram')),
    ADD COLUMN closed_by_device uuid,
    ADD UNIQUE(tenant,venue,actor,staff_id,device_ref),
    ADD CHECK(closed_by_device IS NULL OR (closed_by_device<>device_ref AND revoked_at IS NOT NULL)),
    ADD FOREIGN KEY (tenant,venue,actor,staff_id,closed_by_device)
        REFERENCES club.tariff_session(tenant,venue,actor,staff_id,device_ref);
-- Historical rows have no reliable method. Only set a default for later rows.
ALTER TABLE club.tariff_session ALTER COLUMN opened_via SET DEFAULT
    coalesce(nullif(current_setting('club.opened_via',true),''),'code');
CREATE INDEX personal_devices_recent ON club.tariff_session
    (tenant,venue,actor,staff_id,starts_at DESC,device_ref DESC)
    WHERE staff_id>0 AND revoked_at IS NULL;
CREATE ROLE club_device_guard NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club,migo_session_store TO club_device_guard;
GRANT EXECUTE ON FUNCTION club.actor(),club.staff_id(),club.scoped(int,int),club.staff_session_ok(boolean),
    club.d2_binding() TO club_device_guard;
GRANT SELECT(tenant,venue,actor,staff_id,session_id,device_ref,opened_via,starts_at,expires_at,revoked_at),
    UPDATE(revoked_at,closed_by_device) ON club.tariff_session TO club_device_guard;
GRANT SELECT(tenant_id,account_id,admission_id,session_id,handle,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO club_device_guard;
CREATE POLICY assigned_devices ON club.tariff_session FOR SELECT TO club_device_guard
    USING (club.scoped(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id() AND staff_id>0);
CREATE POLICY assigned_device_revoke ON club.tariff_session FOR UPDATE TO club_device_guard
    USING (club.scoped(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id() AND staff_id>0
        AND session_id<>nullif(current_setting('club.tariff_session',true),'')::uuid AND revoked_at IS NULL)
    WITH CHECK (revoked_at IS NOT NULL AND closed_by_device IS NOT NULL);
CREATE POLICY assigned_devices ON migo_session_store.verified_session FOR SELECT TO club_device_guard
    USING (tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true) AND handle IS NOT NULL);

-- The cursor is an opaque reference within this assignment. Keep it usable
-- when the last device of a page expired or signed out during navigation.
CREATE FUNCTION club.personal_devices(older_than uuid, only_device uuid)
RETURNS TABLE(device uuid, current_device boolean, opened timestamptz, expires timestamptz, method text)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    WITH access AS MATERIALIZED (
        SELECT d.*,clock_timestamp() AS observed FROM club.d2_binding() d
        WHERE club.staff_session_ok(false) AND d.tenant_id::text=current_setting('migo.tenant_id',true)
            AND d.account_id::text=current_setting('migo.session_subject_id',true)
    )
    SELECT t.device_ref,s.session_id=a.session_id,t.starts_at,t.expires_at,t.opened_via
    FROM access a JOIN migo_session_store.verified_session s USING(tenant_id,account_id,admission_id)
    JOIN club.tariff_session t ON s.handle=t.session_id
    WHERE t.revoked_at IS NULL AND s.revoked_at IS NULL AND t.staff_id>0
      AND t.starts_at<=a.observed AND a.observed<t.expires_at
      AND s.starts_at<=a.observed AND a.observed<s.expires_at
      AND (s.session_id=a.session_id OR
          ((only_device IS NULL OR t.device_ref=only_device) AND
           (older_than IS NULL OR (t.starts_at,t.device_ref)<(
               SELECT p.starts_at,p.device_ref FROM club.tariff_session p WHERE p.device_ref=older_than))))
    ORDER BY 2 DESC,t.starts_at DESC,t.device_ref DESC
    LIMIT 10
$$;
ALTER FUNCTION club.personal_devices(uuid,uuid) OWNER TO club_device_guard;
REVOKE ALL ON FUNCTION club.personal_devices(uuid,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.personal_devices(uuid,uuid) TO club_login;

-- An exact target and current actor are required, even if a recent list
-- contained another active device. d2_close revokes its D2 fact atomically.
CREATE FUNCTION club.end_other_device(target uuid) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    source uuid;
BEGIN
    SELECT device INTO source FROM club.personal_devices(NULL,target) WHERE current_device;
    IF source IS NULL OR target IS NULL OR source=target THEN RETURN false; END IF;
    UPDATE club.tariff_session t SET revoked_at=clock_timestamp(),closed_by_device=source
    WHERE t.device_ref=target AND t.staff_id>0 AND t.revoked_at IS NULL AND clock_timestamp()<t.expires_at
        AND t.device_ref IN (SELECT device FROM club.personal_devices(NULL,target) WHERE NOT current_device);
    RETURN FOUND;
END $$;
ALTER FUNCTION club.end_other_device(uuid) OWNER TO club_device_guard;
REVOKE ALL ON FUNCTION club.end_other_device(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.end_other_device(uuid) TO club_login;
