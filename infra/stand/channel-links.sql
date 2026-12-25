-- Opt-in synthetic stand after D1 + D2. App role can consume, never mint or edit, an intent.
CREATE SCHEMA migo_channel;
REVOKE ALL ON SCHEMA migo_channel FROM PUBLIC;
CREATE TABLE migo_channel.installation(
    tenant_id uuid NOT NULL REFERENCES migo_catalog.tenant(id),
    provider text NOT NULL CHECK(provider IN ('Telegram','Max')),
    installation_id uuid NOT NULL,
    PRIMARY KEY(tenant_id,provider,installation_id),
    UNIQUE(provider,installation_id)
);
CREATE TABLE migo_channel.intent(
    tenant_id uuid NOT NULL, account_id uuid NOT NULL, admission_id uuid NOT NULL,
    session_id uuid NOT NULL, venue_id uuid NOT NULL, intent_id uuid NOT NULL,
    provider text NOT NULL, installation_id uuid NOT NULL, subject_id uuid NOT NULL,
    starts_at timestamptz NOT NULL CHECK(isfinite(starts_at)),
    expires_at timestamptz NOT NULL CHECK(isfinite(expires_at) AND expires_at>starts_at),
    PRIMARY KEY(tenant_id,intent_id),
    UNIQUE(tenant_id,account_id,intent_id,provider,installation_id,subject_id),
    FOREIGN KEY(tenant_id,session_id) REFERENCES migo_session_store.verified_session,
    FOREIGN KEY(tenant_id,account_id,admission_id,venue_id) REFERENCES migo_d2_scope.venue_admission,
    FOREIGN KEY(tenant_id,provider,installation_id) REFERENCES migo_channel.installation
);
CREATE TABLE migo_channel.consumed(
    tenant_id uuid NOT NULL, account_id uuid NOT NULL, intent_id uuid NOT NULL,
    provider text NOT NULL, installation_id uuid NOT NULL, subject_id uuid NOT NULL, event_id uuid NOT NULL,
    PRIMARY KEY(tenant_id,account_id,intent_id),
    UNIQUE(tenant_id,provider,installation_id,event_id),
    FOREIGN KEY(tenant_id,account_id,intent_id,provider,installation_id,subject_id)
        REFERENCES migo_channel.intent(tenant_id,account_id,intent_id,provider,installation_id,subject_id)
);
CREATE TABLE migo_channel.binding(
    tenant_id uuid NOT NULL, account_id uuid NOT NULL, intent_id uuid NOT NULL,
    provider text NOT NULL, installation_id uuid NOT NULL, subject_id uuid NOT NULL,
    PRIMARY KEY(tenant_id,provider,installation_id,subject_id),
    UNIQUE(tenant_id,account_id,provider,installation_id),
    FOREIGN KEY(tenant_id,account_id,intent_id) REFERENCES migo_channel.consumed,
    FOREIGN KEY(tenant_id,account_id,intent_id,provider,installation_id,subject_id)
        REFERENCES migo_channel.intent(tenant_id,account_id,intent_id,provider,installation_id,subject_id)
);
ALTER TABLE migo_channel.installation ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_channel.installation FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_channel.intent ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_channel.intent FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_channel.consumed ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_channel.consumed FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_channel.binding ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_channel.binding FORCE ROW LEVEL SECURITY;
CREATE POLICY own_intent ON migo_channel.intent FOR SELECT TO channel_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY claim_event ON migo_channel.consumed FOR INSERT TO channel_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY own_binding ON migo_channel.binding FOR SELECT TO channel_writer
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY insert_binding ON migo_channel.binding FOR INSERT TO channel_writer
    WITH CHECK (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
REVOKE ALL ON ALL TABLES IN SCHEMA migo_channel FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_channel TO channel_writer;
GRANT SELECT ON migo_channel.intent,migo_channel.binding TO channel_writer;
GRANT INSERT ON migo_channel.consumed,migo_channel.binding TO channel_writer;
