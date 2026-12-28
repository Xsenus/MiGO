-- Только для одноразовой D2-пробы, поверх d2-joined-session.sql.
-- Учётная запись и локальный профиль клиента находятся в разных пространствах идентификаторов.
CREATE TABLE migo_d2_scope.client_admission (
    tenant_id uuid NOT NULL,
    account_id uuid NOT NULL,
    admission_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    client_id uuid NOT NULL CHECK (client_id <> '00000000-0000-0000-0000-000000000000'),
    grant_id bigint GENERATED ALWAYS AS IDENTITY CHECK (grant_id > 0),
    revoked_at timestamptz CHECK (isfinite(revoked_at)),
    PRIMARY KEY (tenant_id,grant_id),
    FOREIGN KEY (tenant_id,account_id,admission_id)
        REFERENCES migo_session_store.membership_admission(tenant_id,account_id,admission_id) ON DELETE RESTRICT,
    FOREIGN KEY (tenant_id,venue_id)
        REFERENCES migo_c1_read.venue_calendar_projection(tenant_id,venue_id) ON DELETE RESTRICT
);
CREATE UNIQUE INDEX one_client_per_admission ON migo_d2_scope.client_admission(tenant_id,account_id,admission_id,venue_id)
    WHERE revoked_at IS NULL;
CREATE UNIQUE INDEX one_account_per_client ON migo_d2_scope.client_admission(tenant_id,venue_id,client_id)
    WHERE revoked_at IS NULL;
CREATE TRIGGER revoke_client BEFORE UPDATE ON migo_d2_scope.client_admission
    FOR EACH ROW EXECUTE FUNCTION migo_session_store.one_way_revocation();

ALTER TABLE migo_d2_scope.client_admission ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d2_scope.client_admission FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_tenant ON migo_d2_scope.client_admission TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());

GRANT USAGE ON SCHEMA migo_d2_scope,migo_session_store,migo_catalog,migo_c1_read TO migo_d2_client_reader;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_d2_client_reader;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d2_client_reader;
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d2_client_reader;
GRANT SELECT (tenant_id,enabled,revision) ON migo_c1_read.tenant_state TO migo_d2_client_reader;
GRANT SELECT (tenant_id,account_id,admission_id,venue_id,client_id,grant_id,revoked_at)
    ON migo_d2_scope.client_admission TO migo_d2_client_reader;
GRANT SELECT (tenant_id,venue_id,data_revision) ON migo_c1_read.venue_calendar_projection TO migo_d2_client_reader;
GRANT SELECT (tenant_id,venue_id,id,client_id,starts_at,ends_at,state) ON migo_c1_read.booking TO migo_d2_client_reader;

CREATE POLICY d2_client ON migo_session_store.verified_session FOR SELECT TO migo_d2_client_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND session_id=migo_session_store.scope_uuid('migo.d2_session_id'));
CREATE POLICY d2_client ON migo_session_store.membership_admission FOR SELECT TO migo_d2_client_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d2_client ON migo_c1_read.tenant_state FOR SELECT TO migo_d2_client_reader
    USING (tenant_id=migo_catalog.tenant_scope());
-- GUC задают границы доверенного подключения. Самого совпадения subject и tenant недостаточно.
CREATE POLICY d2_client ON migo_d2_scope.client_admission FOR SELECT TO migo_d2_client_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND revoked_at IS NULL AND (tenant_id,account_id,admission_id) IN (
               SELECT s.tenant_id,s.account_id,s.admission_id
               FROM migo_session_store.verified_session s
               JOIN migo_session_store.membership_admission m USING (tenant_id,account_id,admission_id)
               JOIN migo_c1_read.tenant_state t USING (tenant_id)
               WHERE t.enabled AND m.revoked_at IS NULL AND s.revoked_at IS NULL AND m.admitted_at<=s.starts_at
                 AND s.starts_at<=statement_timestamp() AND statement_timestamp()<s.expires_at));
CREATE POLICY d2_client ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_d2_client_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND (tenant_id,venue_id) IN (
        SELECT c.tenant_id,c.venue_id FROM migo_d2_scope.client_admission c));
CREATE POLICY d2_client ON migo_c1_read.booking FOR SELECT TO migo_d2_client_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND (tenant_id,venue_id,client_id) IN (
        SELECT c.tenant_id,c.venue_id,c.client_id FROM migo_d2_scope.client_admission c));

-- В обоих клубах одинаковые локальные ID и разные сессии. У субъекта нет назначения администратора.
DO $$
DECLARE
    subject constant uuid := '30000000-0000-0000-0000-000000000009';
    admission constant uuid := '70000000-0000-0000-0000-000000000009';
    fixture record;
BEGIN
    FOR fixture IN SELECT * FROM (VALUES
        ('10000000-0000-0000-0000-000000000001'::uuid,'50000000-0000-0000-0000-000000000019'::uuid),
        ('10000000-0000-0000-0000-000000000002'::uuid,'50000000-0000-0000-0000-000000000029'::uuid)
    ) AS pairs(tenant,session_id) LOOP
        PERFORM set_config('migo.tenant_id',fixture.tenant::text,true);
        INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id,admitted_at)
            VALUES (fixture.tenant,subject,admission,statement_timestamp()-interval '2 hours');
        INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (fixture.tenant,subject,admission,fixture.session_id,
                    statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
        INSERT INTO migo_d2_scope.client_admission(tenant_id,account_id,admission_id,venue_id,client_id)
            VALUES (fixture.tenant,subject,admission,'20000000-0000-0000-0000-000000000001',
                    '30000000-0000-0000-0000-000000000006');
    END LOOP;
END;
$$;
