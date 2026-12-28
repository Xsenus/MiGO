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
