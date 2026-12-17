-- Исключительно закрытый C3B2B2 overlay отдельного disposable кластера. Ни EF Up, ни применение на рабочей БД.
DO $$
BEGIN
    IF current_database()<>'migo_stand' OR current_user<>'migo_owner' OR session_user<>'migo_bootstrap'
       OR current_setting('listen_addresses')<>'' OR inet_server_addr() IS NOT NULL
       OR current_setting('server_version_num')::integer/10000<>18
       OR to_regnamespace('migo_d6b2_fixture') IS NULL
       OR to_regnamespace('migo_d6c2_gate') IS NOT NULL OR to_regnamespace('migo_d6c3b1_fixture') IS NOT NULL
       OR NOT EXISTS (SELECT FROM pg_trigger
           WHERE tgrelid='migo_booking.booking'::regclass AND tgname='d6_00_hold_holder' AND tgfoid='migo_booking.guard_hold_holder()'::regprocedure
             AND NOT tgisinternal AND tgenabled='O')
       OR NOT EXISTS (SELECT FROM pg_constraint
           WHERE conrelid='migo_booking.booking'::regclass AND conname='d6b2_holder_admission'
             AND confrelid='migo_session_store.membership_admission'::regclass AND convalidated) THEN
        RAISE check_violation USING MESSAGE='isolated historical receipt prerequisites are missing';
    END IF;
END;
$$;

-- UNIQUE нужен для декларативного FK именно с immutable holder scope. State, TTL и нынешний snapshot не входят.
ALTER TABLE migo_booking.booking ADD CONSTRAINT history_fixture_holder_key
    UNIQUE (tenant_id,id,holder_venue_id,holder_account_id,holder_admission_id) NOT DEFERRABLE;
CREATE SCHEMA migo_hold_history;
REVOKE ALL ON SCHEMA migo_hold_history FROM PUBLIC;

CREATE TABLE migo_hold_history.receipt (
    tenant_id uuid NOT NULL,
    subject_id uuid NOT NULL,
    operation text COLLATE pg_catalog."C" NOT NULL CHECK (operation='hold_replace'),
    key_digest bytea NOT NULL CHECK (octet_length(key_digest)=32),
    venue_id uuid NOT NULL,
    admission_id uuid NOT NULL,
    intent_version smallint NOT NULL CHECK (intent_version=1),
    intent_digest bytea NOT NULL CHECK (octet_length(intent_digest)=32),
    booking_id uuid NOT NULL,
    snapshot_id uuid NOT NULL,
    outcome text COLLATE pg_catalog."C" NOT NULL CHECK (outcome='replacement_held'),
    CONSTRAINT history_operation_key PRIMARY KEY (tenant_id,subject_id,operation,key_digest),
    CONSTRAINT history_exact_holder FOREIGN KEY (tenant_id,booking_id,venue_id,subject_id,admission_id)
        REFERENCES migo_booking.booking(tenant_id,id,holder_venue_id,holder_account_id,holder_admission_id) ON DELETE RESTRICT,
    CONSTRAINT history_exact_snapshot FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id)
        REFERENCES migo_booking.booking_snapshot(tenant_id,booking_id,id,venue_id) ON DELETE RESTRICT,
    CONSTRAINT history_exact_admission FOREIGN KEY (tenant_id,subject_id,admission_id)
        REFERENCES migo_session_store.membership_admission(tenant_id,account_id,admission_id) ON DELETE RESTRICT
);
REVOKE ALL ON TABLE migo_hold_history.receipt FROM PUBLIC;
ALTER TABLE migo_hold_history.receipt ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_hold_history.receipt FORCE ROW LEVEL SECURITY;
CREATE POLICY seed_only ON migo_hold_history.receipt FOR INSERT TO migo_owner
    WITH CHECK (tenant_id=migo_catalog.tenant_scope());

CREATE FUNCTION migo_hold_history.reject_change() RETURNS trigger
LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    RAISE check_violation USING CONSTRAINT='history_immutable',MESSAGE='historical fixture receipt is immutable';
END;
$$;
CREATE TRIGGER history_immutable BEFORE UPDATE OR DELETE ON migo_hold_history.receipt
    FOR EACH ROW EXECUTE FUNCTION migo_hold_history.reject_change();

CREATE FUNCTION migo_hold_history.actor_tenant() RETURNS uuid
LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    SELECT CASE SESSION_USER
        WHEN 'migo_hold_history_a' THEN '10000000-0000-0000-0000-000000000001'::uuid
        WHEN 'migo_hold_history_b' THEN '10000000-0000-0000-0000-000000000002'::uuid
    END;
$$;

GRANT USAGE ON SCHEMA migo_c1_read,migo_catalog,migo_d2_scope,migo_d6b2_fixture,migo_hold_history,migo_session_store TO migo_hold_history_guard;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_hold_history_guard;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at) ON migo_session_store.membership_admission TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_session_store.membership_admission FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant() AND account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text));
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at) ON migo_session_store.verified_session TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_session_store.verified_session FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant() AND account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text));
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d2_scope.venue_admission TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_d2_scope.venue_admission FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant() AND account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text) AND venue_id = migo_session_store.scope_uuid('migo.hold_history_venue_id'::text));
GRANT SELECT (tenant_id,enabled) ON migo_c1_read.tenant_state TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_c1_read.tenant_state FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant());
GRANT SELECT (tenant_id,account_id,venue_id,active) ON migo_c1_read.venue_grant TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_c1_read.venue_grant FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant() AND account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text) AND venue_id = migo_session_store.scope_uuid('migo.hold_history_venue_id'::text));
GRANT SELECT (tenant_id,venue_id) ON migo_c1_read.venue_calendar_projection TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant() AND venue_id = migo_session_store.scope_uuid('migo.hold_history_venue_id'::text));
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d6b2_fixture.permit TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_d6b2_fixture.permit FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant() AND account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text) AND venue_id = migo_session_store.scope_uuid('migo.hold_history_venue_id'::text));
GRANT SELECT (tenant_id,subject_id,admission_id,venue_id,operation,key_digest,intent_version,intent_digest,booking_id,snapshot_id,outcome) ON migo_hold_history.receipt TO migo_hold_history_guard;
CREATE POLICY history_read ON migo_hold_history.receipt FOR SELECT TO migo_hold_history_guard
    USING (tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_hold_history.actor_tenant() AND subject_id = migo_session_store.scope_uuid('migo.session_subject_id'::text) AND venue_id = migo_session_store.scope_uuid('migo.hold_history_venue_id'::text));

-- Отдельные ASCII domain bytes, PostgreSQL native big endian и numeric Unix µs. Перед bind клиент проверяет
-- остаток в 100 ns: PostgreSQL не может обнаружить уже потерянный остаток в переданном timestamptz.
CREATE FUNCTION migo_hold_history.intent_frame(uuid[],timestamp with time zone,timestamp with time zone,integer[]) RETURNS bytea
LANGUAGE plpgsql IMMUTABLE STRICT SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    ids ALIAS FOR $1;
    lo ALIAS FOR $2;
    hi ALIAS FOR $3;
    pad ALIAS FOR $4;
    low_bound CONSTANT timestamptz:='0001-01-01 00:00:00.000001+00'::timestamptz;
    high_bound CONSTANT timestamptz:='9999-12-31 23:59:59.999999+00'::timestamptz;
BEGIN
    IF array_ndims(ids)<>1 OR array_lower(ids,1)<>1 OR cardinality(ids)<>6
       OR array_ndims(pad)<>1 OR array_lower(pad,1)<>1 OR cardinality(pad)<>4
       OR EXISTS (SELECT FROM unnest(ids) u(id) WHERE id IS NULL OR id='00000000-0000-0000-0000-000000000000'::uuid)
       OR ids[5]=ids[6] OR EXISTS (SELECT FROM unnest(pad) u(p) WHERE p IS NULL OR p NOT BETWEEN 0 AND 86400)
       OR NOT (lo>=low_bound AND hi<=high_bound AND lo<hi) THEN RETURN NULL; END IF;
    IF lo-make_interval(secs=>greatest(pad[1],pad[3]))<low_bound
       OR hi+make_interval(secs=>greatest(pad[2],pad[4]))>high_bound THEN RETURN NULL; END IF;
    RETURN convert_to('migo/hold-replace/intent/v1','UTF8')||decode('00','hex')
        ||uuid_send(ids[1])||uuid_send(ids[2])||uuid_send(ids[3])||uuid_send(ids[4])||uuid_send(ids[5])||uuid_send(ids[6])
        ||int8send((extract(epoch FROM lo)*1000000)::bigint)||int8send((extract(epoch FROM hi)*1000000)::bigint)
        ||int4send(pad[1])||int4send(pad[2])||int4send(pad[3])||int4send(pad[4]);
END;
$$;

CREATE FUNCTION migo_hold_history.reconcile(p_session uuid,p_court uuid,p_coach uuid,
    p_start timestamptz,p_end timestamptz,p_pad integer[],p_key_digest bytea)
RETURNS TABLE (booking_id uuid,snapshot_id uuid)
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET lock_timeout='2500ms' AS $$
DECLARE
    tenant uuid:=migo_hold_history.actor_tenant();
    subject uuid:=migo_session_store.scope_uuid('migo.session_subject_id');
    venue uuid:=migo_session_store.scope_uuid('migo.hold_history_venue_id');
BEGIN
    IF current_setting('transaction_read_only')<>'on' OR current_setting('transaction_isolation')<>'read committed'
       OR tenant IS NULL OR tenant IS DISTINCT FROM migo_catalog.tenant_scope()
       OR subject IS NULL OR venue IS NULL OR p_session IS NULL
       OR p_key_digest IS NULL OR octet_length(p_key_digest)<>32 THEN RETURN; END IF;

    -- Только tenant xact gate: нет access к книге, resource locks или вещного разрешения на новую команду.
    -- VOLATILE выполняет следующий SELECT со свежим READ COMMITTED snapshot уже после возможного wait.
    PERFORM pg_advisory_xact_lock(184161052,hashtext(tenant::text));
    RETURN QUERY
    WITH seen AS MATERIALIZED (SELECT clock_timestamp() AS t),
    active AS MATERIALIZED (
        SELECT j.admission_id
        FROM migo_session_store.verified_session j
        JOIN migo_session_store.membership_admission m USING(tenant_id,account_id,admission_id)
        JOIN migo_d2_scope.venue_admission a USING(tenant_id,account_id,admission_id)
        JOIN migo_c1_read.tenant_state org ON org.tenant_id=a.tenant_id AND org.enabled
        JOIN migo_c1_read.venue_grant g ON (g.tenant_id,g.account_id,g.venue_id)=(a.tenant_id,a.account_id,a.venue_id) AND g.active
        JOIN migo_c1_read.venue_calendar_projection v ON (v.tenant_id,v.venue_id)=(a.tenant_id,a.venue_id)
        JOIN migo_d6b2_fixture.permit p ON (p.tenant_id,p.account_id,p.admission_id,p.venue_id)=
            (a.tenant_id,a.account_id,a.admission_id,a.venue_id)
        CROSS JOIN seen
        WHERE (j.tenant_id,j.account_id,j.session_id,a.venue_id)=(tenant,subject,p_session,venue)
          AND m.revoked_at IS NULL AND j.revoked_at IS NULL AND m.admitted_at<=j.starts_at
          AND j.starts_at<=seen.t AND seen.t<j.expires_at
    )
    SELECT r.booking_id,r.snapshot_id FROM active a JOIN migo_hold_history.receipt r
      ON (r.tenant_id,r.subject_id,r.operation,r.key_digest)=(tenant,subject,'hold_replace',p_key_digest)
    WHERE r.venue_id=venue AND r.admission_id=a.admission_id
      AND r.intent_version=1 AND r.outcome='replacement_held'
      AND r.intent_digest=sha256(migo_hold_history.intent_frame(
          ARRAY[tenant,subject,venue,a.admission_id,p_court,p_coach],p_start,p_end,p_pad));
END;
$$;

REVOKE ALL ON ALL FUNCTIONS IN SCHEMA migo_hold_history FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_hold_history TO migo_hold_history_a,migo_hold_history_b;
GRANT EXECUTE ON FUNCTION migo_hold_history.reconcile(uuid,uuid,uuid,timestamp with time zone,timestamp with time zone,integer[],bytea) TO migo_hold_history_a,migo_hold_history_b;
