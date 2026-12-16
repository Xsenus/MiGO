-- Только синтетические аккаунты, сессии и окна проекции.
SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000001';
INSERT INTO migo_c1_read.tenant_state VALUES (migo_catalog.tenant_scope(),true);
INSERT INTO migo_c1_read.membership VALUES
  (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000001',true),
  (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000002',true);
INSERT INTO migo_c1_read.session(tenant_id,account_id,session_id,starts_at,expires_at)
SELECT migo_catalog.tenant_scope(), account::uuid, id::uuid, statement_timestamp()+starts, statement_timestamp()+ends
FROM (VALUES
 ('30000000-0000-0000-0000-000000000001','50000000-0000-0000-0000-000000000001',interval '-1 hour',interval '1 hour'),
 ('30000000-0000-0000-0000-000000000001','50000000-0000-0000-0000-000000000002',interval '-2 hours',interval '-1 hour'),
 ('30000000-0000-0000-0000-000000000001','50000000-0000-0000-0000-000000000003',interval '1 hour',interval '2 hours'),
 ('30000000-0000-0000-0000-000000000002','50000000-0000-0000-0000-000000000004',interval '-1 hour',interval '1 hour')
) AS fixture(account,id,starts,ends);
INSERT INTO migo_c1_read.venue_calendar_projection(tenant_id,venue_id) VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001'),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000002');
INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000001','20000000-0000-0000-0000-000000000001',true),
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000002','20000000-0000-0000-0000-000000000002',true);
INSERT INTO migo_c1_read.booking VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000001',
   '30000000-0000-0000-0000-000000000002','2030-01-02 10:00+00','2030-01-02 11:00+00',2),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000002','40000000-0000-0000-0000-000000000001',
   '30000000-0000-0000-0000-000000000001','2030-01-02 12:00+00','2030-01-02 13:00+00',2),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000003',
   '30000000-0000-0000-0000-000000000002',TIMESTAMPTZ '9999-12-31 00:00+00' + INTERVAL '24 hours',
   TIMESTAMPTZ '9999-12-31 00:00+00' + INTERVAL '25 hours',2);

SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000002';
INSERT INTO migo_c1_read.tenant_state VALUES (migo_catalog.tenant_scope(),true);
INSERT INTO migo_c1_read.membership VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000001',true);
INSERT INTO migo_c1_read.session(tenant_id,account_id,session_id,starts_at,expires_at) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000001','50000000-0000-0000-0000-000000000001',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
INSERT INTO migo_c1_read.venue_calendar_projection(tenant_id,venue_id) VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001');
INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000001','20000000-0000-0000-0000-000000000001',true);
INSERT INTO migo_c1_read.booking VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000001',
  '30000000-0000-0000-0000-000000000001','2030-01-02 14:00+00','2030-01-02 15:00+00',2);
