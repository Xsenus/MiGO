-- Только временная роль доказательства. Ограничение tenant A не зависит от произвольного GUC.
GRANT USAGE ON SCHEMA migo_session_store TO migo_session_probe_revoker;
GRANT EXECUTE ON FUNCTION migo_session_store.scope_uuid(text) TO migo_session_probe_revoker;
GRANT SELECT (tenant_id,account_id,admission_id,revoked_at), UPDATE (revoked_at)
    ON migo_session_store.membership_admission TO migo_session_probe_revoker;
GRANT SELECT (tenant_id,account_id,session_id,revoked_at), UPDATE (revoked_at)
    ON migo_session_store.verified_session TO migo_session_probe_revoker;

CREATE POLICY fixture_revoke_select ON migo_session_store.membership_admission FOR SELECT TO migo_session_probe_revoker
    USING (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_session_store.scope_uuid('migo.tenant_id')
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY fixture_revoke_update ON migo_session_store.membership_admission FOR UPDATE TO migo_session_probe_revoker
    USING (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_session_store.scope_uuid('migo.tenant_id')
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'))
    WITH CHECK (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_session_store.scope_uuid('migo.tenant_id')
                AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY fixture_revoke_select ON migo_session_store.verified_session FOR SELECT TO migo_session_probe_revoker
    USING (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_session_store.scope_uuid('migo.tenant_id')
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY fixture_revoke_update ON migo_session_store.verified_session FOR UPDATE TO migo_session_probe_revoker
    USING (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_session_store.scope_uuid('migo.tenant_id')
           AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'))
    WITH CHECK (tenant_id='10000000-0000-0000-0000-000000000001' AND tenant_id=migo_session_store.scope_uuid('migo.tenant_id')
                AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));

-- Существующие клубы каталога, одинаковые opaque account/admission, но непереиспользуемые ID сессий.
SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000001';
INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id,admitted_at)
VALUES (migo_session_store.scope_uuid('migo.tenant_id'),'30000000-0000-0000-0000-000000000001',
        '70000000-0000-0000-0000-000000000001',clock_timestamp()-interval '2 hours'),
       (migo_session_store.scope_uuid('migo.tenant_id'),'30000000-0000-0000-0000-000000000002',
        '70000000-0000-0000-0000-000000000002',clock_timestamp()-interval '2 hours');
INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
SELECT migo_session_store.scope_uuid('migo.tenant_id'),'30000000-0000-0000-0000-000000000001',
       '70000000-0000-0000-0000-000000000001',s,clock_timestamp()+starts,clock_timestamp()+ends
FROM (VALUES
    ('50000000-0000-0000-0000-000000000001'::uuid,interval '-1 hour',interval '1 hour'),
    ('50000000-0000-0000-0000-000000000002'::uuid,interval '-1 hour',interval '1 hour'),
    ('50000000-0000-0000-0000-000000000003'::uuid,interval '-1 hour',interval '-1 minute'),
    ('50000000-0000-0000-0000-000000000004'::uuid,interval '1 hour',interval '2 hours')
) p(s,starts,ends);

SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000002';
INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id,admitted_at)
VALUES (migo_session_store.scope_uuid('migo.tenant_id'),'30000000-0000-0000-0000-000000000001',
        '70000000-0000-0000-0000-000000000001',clock_timestamp()-interval '2 hours');
INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
VALUES (migo_session_store.scope_uuid('migo.tenant_id'),'30000000-0000-0000-0000-000000000001',
        '70000000-0000-0000-0000-000000000001','50000000-0000-0000-0000-000000000005',
        clock_timestamp()-interval '1 hour',clock_timestamp()+interval '1 hour');
