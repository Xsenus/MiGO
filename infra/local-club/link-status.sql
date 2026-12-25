-- Opaque change token distinct from the original proof and from the account.
ALTER TABLE migo_channel.binding
    ADD COLUMN link_version uuid NOT NULL DEFAULT gen_random_uuid(),
    ADD COLUMN linked_at timestamptz NOT NULL DEFAULT clock_timestamp();

-- Each synthetic assignment gets distinct fictitious messenger profiles.
-- Enrollment also covers new staff added after reopening an installation.
INSERT INTO migo_channel.installation
    SELECT id,provider,gen_random_uuid() FROM migo_catalog.tenant CROSS JOIN (VALUES('Telegram'),('Max')) p(provider);
ALTER TABLE club.d2_account
    ADD COLUMN simulated_user bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
    ADD COLUMN simulated_max uuid NOT NULL DEFAULT gen_random_uuid(),
    ADD COLUMN simulated_telegram uuid NOT NULL DEFAULT gen_random_uuid();
GRANT USAGE ON SCHEMA migo_channel TO club_tariff_guard;
GRANT SELECT ON migo_channel.installation,migo_channel.intent,migo_channel.binding,
    migo_channel.consumed,migo_channel.withdrawal TO club_tariff_guard;
CREATE POLICY route_status ON migo_channel.installation FOR SELECT TO club_tariff_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true));
CREATE POLICY pending_status ON migo_channel.intent FOR SELECT TO club_tariff_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY confirmed_status ON migo_channel.binding FOR SELECT TO club_tariff_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY claimed_status ON migo_channel.consumed FOR SELECT TO club_tariff_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE POLICY cancelled_status ON migo_channel.withdrawal FOR SELECT TO club_tariff_guard
    USING(tenant_id::text=current_setting('migo.tenant_id',true)
        AND account_id::text=current_setting('migo.session_subject_id',true));
CREATE INDEX active_channel_requests ON migo_channel.intent(tenant_id,account_id,session_id,provider,expires_at DESC);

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
GRANT EXECUTE ON FUNCTION club.link_status() TO club_runtime,club_login;
