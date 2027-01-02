-- Synthetic LocalClub channels only. Supply the catalog and gate expected by the unmodified
-- stand schema. The caller holds club.admit_staff and the D2 row locks until
-- the channel transaction finishes. Neither channel login can issue a session.
CREATE SCHEMA migo_catalog;
CREATE SCHEMA migo_c2_gate;
CREATE TABLE migo_catalog.tenant(id uuid PRIMARY KEY REFERENCES migo_c1_read.tenant_state);
INSERT INTO migo_catalog.tenant SELECT tenant_id FROM migo_c1_read.tenant_state;
CREATE ROLE channel_writer LOGIN NOSUPERUSER NOBYPASSRLS;
CREATE ROLE channel_consent LOGIN NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE postgres TO channel_writer,channel_consent;
DO $$ BEGIN
    EXECUTE format('ALTER ROLE channel_consent PASSWORD %L',current_setting('club.consent_pass'));
    EXECUTE format('ALTER ROLE channel_writer PASSWORD %L',current_setting('club.writer_pass'));
END $$;
CREATE FUNCTION migo_session_store.scope_uuid(text) RETURNS uuid
LANGUAGE sql STABLE SET search_path = pg_catalog,pg_temp AS $$
    SELECT nullif(current_setting($1,true),'')::uuid
$$;
CREATE FUNCTION migo_catalog.tenant_scope() RETURNS uuid
LANGUAGE sql STABLE SET search_path = pg_catalog,pg_temp AS $$
    SELECT migo_session_store.scope_uuid('migo.tenant_id')
$$;
CREATE FUNCTION migo_c2_gate.lock_current_tenant() RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog,pg_temp AS $$
DECLARE t uuid := migo_catalog.tenant_scope();
BEGIN
    IF t IS NULL THEN RETURN false; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('club:channels:' || t::text,0));
    RETURN true;
END $$;

GRANT USAGE ON SCHEMA migo_catalog,migo_c2_gate,migo_c1_read,migo_session_store,migo_d2_scope
    TO channel_writer,channel_consent;
GRANT EXECUTE ON FUNCTION migo_session_store.scope_uuid(text),migo_catalog.tenant_scope(),
    migo_c2_gate.lock_current_tenant() TO channel_writer,channel_consent;
GRANT SELECT(tenant_id,enabled,revision) ON migo_c1_read.tenant_state TO channel_writer,channel_consent;
GRANT SELECT(tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO channel_writer,channel_consent;
GRANT SELECT(tenant_id,account_id,admission_id,admitted_at,revoked_at) ON migo_session_store.membership_admission
    TO channel_writer,channel_consent;
GRANT SELECT(tenant_id,account_id,venue_id,active,revision) ON migo_c1_read.venue_grant
    TO channel_writer,channel_consent;
GRANT SELECT ON migo_d2_scope.venue_admission TO channel_writer,channel_consent;
ALTER POLICY own_tenant ON migo_c1_read.tenant_state TO club_runtime,club_play,club_login,channel_writer,channel_consent;
ALTER POLICY own_grant ON migo_c1_read.venue_grant TO club_runtime,club_play,club_login,channel_writer,channel_consent;
ALTER POLICY own_venue ON migo_d2_scope.venue_admission TO club_runtime,club_play,club_login,channel_writer,channel_consent;
ALTER POLICY own_admission ON migo_session_store.membership_admission
    TO club_runtime,club_play,club_login,channel_writer,channel_consent;
CREATE POLICY channel_device ON migo_session_store.verified_session FOR SELECT TO channel_writer,channel_consent
    USING(handle IS NOT NULL AND tenant_id=migo_catalog.tenant_scope()
        AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
        AND session_id=migo_session_store.scope_uuid('migo.channel_session'));
