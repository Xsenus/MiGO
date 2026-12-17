-- Дополнительный SQL только в D6B4A standalone setup. Не выдаётся D6B3 или application runtime.
GRANT USAGE ON SCHEMA migo_d6b4_gate,migo_booking,migo_catalog,migo_session_store TO migo_d6b4_row_guard;
GRANT EXECUTE ON FUNCTION migo_d6b4_gate.allowed_org(uuid),migo_d6b4_gate.held_windows(),
    migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_d6b4_row_guard;

-- Для SELECT FOR UPDATE PostgreSQL требует хотя бы одну UPDATE-колонку. Никакой другой
-- DML-колонки/таблицы или пути входа; UPDATE USING участвует в блокировке, WITH CHECK(false) блокирует новое значение.
GRANT SELECT (tenant_id,id,current_snapshot_id,state,holder_account_id,holder_venue_id), UPDATE (state)
    ON migo_booking.booking TO migo_d6b4_row_guard;

CREATE POLICY d6b4_row_read ON migo_booking.booking FOR SELECT TO migo_d6b4_row_guard
    USING ((tenant_id,id,current_snapshot_id,holder_account_id,holder_venue_id)=
             (migo_catalog.tenant_scope(),migo_session_store.scope_uuid('migo.d6b4_booking_id'),
              migo_session_store.scope_uuid('migo.d6b4_snapshot_id'),migo_session_store.scope_uuid('migo.session_subject_id'),
              migo_session_store.scope_uuid('migo.d6b4_venue_id'))
           AND migo_d6b4_gate.allowed_org(tenant_id) AND state='held');
CREATE POLICY d6b4_row_lock ON migo_booking.booking FOR UPDATE TO migo_d6b4_row_guard
    USING ((tenant_id,id,current_snapshot_id,holder_account_id,holder_venue_id)=
             (migo_catalog.tenant_scope(),migo_session_store.scope_uuid('migo.d6b4_booking_id'),
              migo_session_store.scope_uuid('migo.d6b4_snapshot_id'),migo_session_store.scope_uuid('migo.session_subject_id'),
              migo_session_store.scope_uuid('migo.d6b4_venue_id'))
           AND migo_d6b4_gate.allowed_org(tenant_id) AND state='held')
    WITH CHECK (false);

CREATE FUNCTION migo_d6b4_gate.lock_original() RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    t uuid:=migo_catalog.tenant_scope();
    b uuid:=migo_session_store.scope_uuid('migo.d6b4_booking_id');
    s uuid:=migo_session_store.scope_uuid('migo.d6b4_snapshot_id');
BEGIN
    -- held_windows() перепроверяет SESSION_USER + полный exact auth/pair и фактический tenant lock.
    -- До row lock все физические resource lock keys должны уже принадлежать этому backend.
    IF NOT coalesce((SELECT bool_and(EXISTS (SELECT FROM pg_catalog.pg_locks l
            WHERE l.pid=pg_catalog.pg_backend_pid() AND l.locktype='advisory' AND l.classid=184161053
              AND l.objid::bigint=(pg_catalog.hashtext(t::text||':'||needed.resource_id::text)::bigint & 4294967295)
              AND l.objsubid=2 AND l.granted AND l.mode='ExclusiveLock'))
          FROM migo_d6b4_gate.held_windows() needed),false) THEN
        RETURN false;
    END IF;

    PERFORM b0.id FROM migo_booking.booking b0
      WHERE (b0.tenant_id,b0.id,b0.current_snapshot_id)=(t,b,s) AND b0.state='held'
      FOR UPDATE OF b0;
    RETURN FOUND;
END;
$$;
REVOKE ALL ON FUNCTION migo_d6b4_gate.lock_original() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION migo_d6b4_gate.lock_original() TO migo_d6b4_a,migo_d6b4_b;
