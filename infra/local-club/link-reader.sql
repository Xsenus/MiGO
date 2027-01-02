CREATE FUNCTION club.link_status()
RETURNS TABLE(provider text,installation uuid,subject uuid,simulated_user bigint,confirmed boolean,
              pending uuid,request_id uuid,starts_at timestamptz,expires_at timestamptz,link_version uuid)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    WITH profile AS (
        SELECT d.*,r.provider,r.installation_id,a.simulated_user,
            CASE r.provider WHEN 'Max' THEN a.simulated_max ELSE a.simulated_telegram END AS subject_id
        FROM club.d2_binding() d JOIN club.d2_account a USING(account_id)
        JOIN migo_channel.installation r USING(tenant_id)
        WHERE a.staff_id>0
    )
    SELECT p.provider,p.installation_id,p.subject_id,p.simulated_user,b.intent_id IS NOT NULL,
           w.intent_id,w.request_id,w.starts_at,w.expires_at,b.link_version
    FROM profile p
    LEFT JOIN migo_channel.binding b USING(tenant_id,account_id,provider,installation_id,subject_id)
    LEFT JOIN LATERAL (
        SELECT i.intent_id,i.request_id,i.starts_at,i.expires_at
        FROM migo_channel.intent i
        LEFT JOIN migo_channel.consumed c USING(tenant_id,account_id,intent_id)
        LEFT JOIN migo_channel.withdrawal x USING(tenant_id,account_id,intent_id)
        WHERE i.tenant_id=p.tenant_id AND i.account_id=p.account_id AND i.provider=p.provider
          AND i.installation_id=p.installation_id AND i.subject_id=p.subject_id
          AND i.session_id=p.session_id AND i.admission_id=p.admission_id AND i.venue_id=p.venue_id
          AND i.expires_at>clock_timestamp() AND c.intent_id IS NULL AND x.intent_id IS NULL
        ORDER BY i.expires_at DESC LIMIT 1
    ) w ON b.intent_id IS NULL
    ORDER BY p.provider
$$;
ALTER FUNCTION club.link_status() OWNER TO club_tariff_guard;
REVOKE ALL ON FUNCTION club.link_status() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.link_status() TO club_runtime,club_login;
