-- Устанавливает только bootstrap после отдельного manifest. Права и owner ранее проверенной функции не меняются.
CREATE OR REPLACE FUNCTION migo_d6b4b_exec.pending_valid(p_key text) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT p_key IS NOT NULL AND migo_d6b4b_exec.final_matches(
         migo_session_store.scope_uuid('migo.d6b4b_booking_id'),migo_session_store.scope_uuid('migo.d6b4b_snapshot_id'),p_key)
         AND migo_d6b5_effect.pending_same_xid();
$$;
REVOKE ALL ON FUNCTION migo_d6b4b_exec.pending_valid(text) FROM PUBLIC;
