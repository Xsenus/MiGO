-- C2 к этому моменту доказан и сверён независимо. Другие аккаунты/брони позволяют перепроверить C3.
SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000001';
INSERT INTO migo_c1_read.membership VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007',true),
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000008',true);
INSERT INTO migo_c1_read.session(tenant_id,account_id,session_id,starts_at,expires_at) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007','50000000-0000-0000-0000-000000000007',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour'),
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007','50000000-0000-0000-0000-000000000009',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour'),
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000008','50000000-0000-0000-0000-000000000008',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active,move_allowed) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007','20000000-0000-0000-0000-000000000001',true,true),
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007','20000000-0000-0000-0000-000000000002',true,true),
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000008','20000000-0000-0000-0000-000000000001',true,true);
INSERT INTO migo_c1_read.booking(tenant_id,venue_id,id,client_id,starts_at,ends_at,state,item_id) VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000007',
  '30000000-0000-0000-0000-000000000007','2030-01-02 10:00+00','2030-01-02 11:00+00',2,'60000000-0000-0000-0000-000000000001'),
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000002','40000000-0000-0000-0000-000000000007',
  '30000000-0000-0000-0000-000000000007','2030-01-02 12:00+00','2030-01-02 13:00+00',2,'60000000-0000-0000-0000-000000000003');

SET LOCAL migo.tenant_id = '10000000-0000-0000-0000-000000000002';
-- Третья допустимая цель B1 для конкурирующего переноса C7, отличная от исходной и выбранной.
INSERT INTO migo_c1_read.booking_item(tenant_id,venue_id,id) VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','60000000-0000-0000-0000-000000000006');
INSERT INTO migo_c1_read.membership VALUES (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007',true);
INSERT INTO migo_c1_read.session(tenant_id,account_id,session_id,starts_at,expires_at) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007','50000000-0000-0000-0000-000000000007',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active,move_allowed) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007','20000000-0000-0000-0000-000000000001',true,true);
INSERT INTO migo_c1_read.booking(tenant_id,venue_id,id,client_id,starts_at,ends_at,state,item_id) VALUES
 (migo_catalog.tenant_scope(),'20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000007',
  '30000000-0000-0000-0000-000000000007','2030-01-02 14:00+00','2030-01-02 15:00+00',2,'60000000-0000-0000-0000-000000000004');

-- C4 после известного отката использует отдельную актуальную сессию того же автора.
INSERT INTO migo_c1_read.session(tenant_id,account_id,session_id,starts_at,expires_at) VALUES
 (migo_catalog.tenant_scope(),'30000000-0000-0000-0000-000000000007','50000000-0000-0000-0000-000000000009',
  statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');

-- Известное серверное отклонение COMMIT в отрицательной пробе, не имитация реального сетевого обрыва.
CREATE FUNCTION migo_c3_receipt.fixture_reject_commit() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
    IF NEW.command_key = 'fixture-force-commit-abort' THEN
        RAISE check_violation USING MESSAGE = 'synthetic deferred receipt guard';
    END IF;
    RETURN NULL;
END;
$$;
REVOKE ALL ON FUNCTION migo_c3_receipt.fixture_reject_commit() FROM PUBLIC;
CREATE CONSTRAINT TRIGGER c3_fixture_reject_commit AFTER INSERT ON migo_c3_receipt.move_receipt
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION migo_c3_receipt.fixture_reject_commit();
