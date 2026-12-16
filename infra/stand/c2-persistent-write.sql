-- Отдельный испытательный контур записи; в продукте не применяется и не открывает доступ к штатному каталогу.
CREATE SCHEMA migo_c2_gate;
CREATE SCHEMA migo_c2_control;
REVOKE ALL ON SCHEMA migo_c2_gate,migo_c2_control FROM PUBLIC;

-- Одна блокировка на tenant и одна очередность: lock до auth-проверки/изменения и до row locks.
-- Коллизии 32-bit hash только сериализуют лишние клубы, не разрешают чужую запись.
CREATE FUNCTION migo_c2_gate.lock_current_tenant() RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY INVOKER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    t uuid := migo_catalog.tenant_scope();
BEGIN
    IF t IS NULL THEN RETURN false; END IF;
    PERFORM pg_catalog.pg_advisory_xact_lock(184161052, pg_catalog.hashtext(t::text));
    RETURN true;
END;
$$;
REVOKE ALL ON FUNCTION migo_c2_gate.lock_current_tenant() FROM PUBLIC;

CREATE FUNCTION migo_c2_control.revoke_current_membership(subject uuid) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    t uuid := migo_catalog.tenant_scope();
    -- SESSION_USER остаётся исходным LOGIN даже под SECURITY DEFINER. GUC маршрутизирует, но не даёт прав.
    allowed_tenant uuid := CASE SESSION_USER
        WHEN 'migo_c2_revoker_a' THEN '10000000-0000-0000-0000-000000000001'::uuid
        WHEN 'migo_c2_revoker_b' THEN '10000000-0000-0000-0000-000000000002'::uuid
        ELSE NULL
    END;
BEGIN
    IF allowed_tenant IS NULL OR t IS DISTINCT FROM allowed_tenant OR subject IS NULL THEN RETURN false; END IF;
    IF NOT migo_c2_gate.lock_current_tenant() THEN RETURN false; END IF;
    UPDATE migo_c1_read.membership AS m SET active=false
        WHERE m.tenant_id=t AND m.account_id=subject AND m.active;
    RETURN FOUND;
END;
$$;
REVOKE ALL ON FUNCTION migo_c2_control.revoke_current_membership(uuid) FROM PUBLIC;

GRANT USAGE ON SCHEMA migo_c2_control TO migo_c2_revoker_a,migo_c2_revoker_b;
GRANT EXECUTE ON FUNCTION migo_c2_control.revoke_current_membership(uuid) TO migo_c2_revoker_a,migo_c2_revoker_b;

CREATE TABLE migo_c1_read.booking_item (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    id uuid NOT NULL,
    PRIMARY KEY (tenant_id, venue_id, id),
    FOREIGN KEY (tenant_id, venue_id) REFERENCES migo_c1_read.venue_calendar_projection(tenant_id, venue_id)
);
ALTER TABLE migo_c1_read.booking_item ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c1_read.booking_item FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON migo_c1_read.booking_item TO migo_owner
    USING (tenant_id = migo_catalog.tenant_scope()) WITH CHECK (tenant_id = migo_catalog.tenant_scope());
ALTER TABLE migo_c1_read.booking ADD COLUMN item_id uuid;
ALTER TABLE migo_c1_read.booking ADD CONSTRAINT c2_booking_item
    FOREIGN KEY (tenant_id, venue_id, item_id) REFERENCES migo_c1_read.booking_item(tenant_id, venue_id, id);

-- Функция уже имеет статический SQL, закреплённый search_path и закрытый EXECUTE.
-- Только триггер может увеличить ревизию; писатель не получает UPDATE на таблицу ревизий.
ALTER FUNCTION migo_c1_read.advance_data_revision() SECURITY DEFINER;
REVOKE ALL ON FUNCTION migo_c1_read.advance_data_revision() FROM PUBLIC;
ALTER POLICY tenant_scope ON migo_c1_read.tenant_state TO migo_owner,migo_c1_reader,migo_c2_writer;
ALTER POLICY tenant_scope ON migo_c1_read.membership TO migo_owner,migo_c1_reader,migo_c2_writer;
ALTER POLICY tenant_scope ON migo_c1_read.session TO migo_owner,migo_c1_reader,migo_c2_writer;
ALTER POLICY tenant_scope ON migo_c1_read.venue_grant TO migo_owner,migo_c1_reader,migo_c2_writer;
ALTER POLICY tenant_scope ON migo_c1_read.venue_calendar_projection TO migo_owner,migo_c1_reader,migo_c2_writer;
ALTER POLICY tenant_scope ON migo_c1_read.booking TO migo_owner,migo_c1_reader,migo_c2_writer;

GRANT USAGE ON SCHEMA migo_c1_read,migo_catalog,migo_c2_gate TO migo_c2_writer;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_c2_gate.lock_current_tenant() TO migo_c2_writer;
GRANT SELECT ON migo_c1_read.tenant_state,migo_c1_read.membership,migo_c1_read.session,
    migo_c1_read.venue_grant,migo_c1_read.venue_calendar_projection,migo_c1_read.booking TO migo_c2_writer;
GRANT UPDATE (item_id) ON migo_c1_read.booking TO migo_c2_writer;
