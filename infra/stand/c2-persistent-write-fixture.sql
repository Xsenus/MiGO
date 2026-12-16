-- Узкая тестовая привязка карточки; прошлые C1 строки (item_id NULL) не меняются.
SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000001';
INSERT INTO migo_c1_read.membership VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006',true);
INSERT INTO migo_c1_read.session(tenant_id,account_id,session_id,starts_at,expires_at) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','50000000-0000-0000-0000-000000000006',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active,move_allowed) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','20000000-0000-0000-0000-000000000001',true,true),
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','20000000-0000-0000-0000-000000000002',true,false);
INSERT INTO migo_c1_read.booking_item VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','60000000-0000-0000-0000-000000000001'),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','60000000-0000-0000-0000-000000000002'),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000002','60000000-0000-0000-0000-000000000003');
INSERT INTO migo_c1_read.booking VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000006',
  '30000000-0000-0000-0000-000000000006','2030-01-02 10:00+00','2030-01-02 11:00+00',2,'60000000-0000-0000-0000-000000000001'),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000002','40000000-0000-0000-0000-000000000006',
  '30000000-0000-0000-0000-000000000006','2030-01-02 12:00+00','2030-01-02 13:00+00',2,'60000000-0000-0000-0000-000000000003');

SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000002';
INSERT INTO migo_c1_read.membership VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006',true);
INSERT INTO migo_c1_read.session(tenant_id,account_id,session_id,starts_at,expires_at) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','50000000-0000-0000-0000-000000000006',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active,move_allowed) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000006','20000000-0000-0000-0000-000000000001',true,true);
INSERT INTO migo_c1_read.booking_item VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','60000000-0000-0000-0000-000000000004'),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','60000000-0000-0000-0000-000000000005');
INSERT INTO migo_c1_read.booking VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000006',
  '30000000-0000-0000-0000-000000000006','2030-01-02 14:00+00','2030-01-02 15:00+00',2,'60000000-0000-0000-0000-000000000004');
