-- C3B2C1: только отдельная disposable копия после baseline seed, не EF Up и не writer.
DO $$
BEGIN
    IF current_database()<>'migo_stand' OR current_user<>'migo_owner' OR session_user<>'migo_bootstrap'
       OR current_setting('listen_addresses')<>'' OR inet_server_addr() IS NOT NULL
       OR current_setting('server_version_num')::int/10000<>18 OR current_setting('session_replication_role')<>'origin'
       OR nullif(current_setting('migo.stand_run',true),'') IS NULL
       OR to_regnamespace('migo_hold_history') IS NULL
       OR to_regnamespace('migo_d6c3b1_fixture') IS NOT NULL OR to_regnamespace('migo_d6b4b_exec') IS NOT NULL
       OR NOT EXISTS(SELECT FROM pg_constraint WHERE conrelid='migo_booking.booking'::regclass
            AND conname='history_fixture_holder_key' AND convalidated AND NOT condeferrable) THEN
        RAISE check_violation USING MESSAGE='C3B2C1 requires its isolated baseline';
    END IF;
    -- Exact child RLS не скрывает лишний допустимый child: native D3 допускает не более двух типов,
    -- одну requirement на тип и одну allocation на requirement; NULL не обходит native FK.
    -- Не считаем отдельно дубликат того же shape: он не заменяет отсутствующий другой edge.
    IF (SELECT count(DISTINCT (c.conrelid,pg_get_constraintdef(c.oid,false))) FROM pg_constraint c
          WHERE (c.conrelid,pg_get_constraintdef(c.oid,false)) IN (
             ('migo_booking.snapshot_requirement'::regclass,$d$CHECK ((kind = ANY (ARRAY['court'::text, 'coach'::text])))$d$),
             ('migo_booking.snapshot_requirement'::regclass,'UNIQUE (tenant_id, booking_id, snapshot_id, kind)'),
             ('migo_booking.snapshot_requirement'::regclass,
              'FOREIGN KEY (tenant_id, booking_id, snapshot_id, venue_id, game) REFERENCES migo_booking.booking_snapshot(tenant_id, booking_id, id, venue_id, game) ON DELETE RESTRICT'),
             ('migo_booking.allocation'::regclass,$d$CHECK ((kind = ANY (ARRAY['court'::text, 'coach'::text])))$d$),
             ('migo_booking.allocation'::regclass,'UNIQUE (tenant_id, booking_id, snapshot_id, requirement_id)'),
             ('migo_booking.allocation'::regclass,
              'FOREIGN KEY (tenant_id, booking_id, snapshot_id, requirement_id, venue_id, kind, during) REFERENCES migo_booking.snapshot_requirement(tenant_id, booking_id, snapshot_id, id, venue_id, kind, during) ON DELETE RESTRICT'))
            AND c.convalidated AND c.conenforced AND NOT c.condeferrable
            AND (c.contype<>'f' OR (SELECT count(*)=4 AND bool_and(t.tgisinternal AND t.tgenabled IN ('O','A'))
                                     FROM pg_trigger t WHERE t.tgconstraint=c.oid)))<>6
       OR (SELECT count(*) FROM pg_attribute a WHERE a.attnotnull AND NOT a.attisdropped AND
           ((a.attrelid='migo_booking.snapshot_requirement'::regclass
             AND a.attname IN ('tenant_id','booking_id','snapshot_id','id','venue_id','kind','game','during'))
           OR (a.attrelid='migo_booking.allocation'::regclass
             AND a.attname IN ('tenant_id','booking_id','snapshot_id','requirement_id','venue_id','kind','during'))))<>15 THEN
        RAISE check_violation USING MESSAGE='C3B2C1 requires exact closed native child edges';
    END IF;
END;
$$;

CREATE SCHEMA migo_c3b2c1_guard;
REVOKE ALL ON SCHEMA migo_c3b2c1_guard FROM PUBLIC;

CREATE TABLE migo_c3b2c1_guard.witness (
    command_xid xid8 PRIMARY KEY DEFAULT pg_current_xact_id(),
    tenant uuid NOT NULL,
    venue uuid NOT NULL,
    subject uuid NOT NULL,
    admission uuid NOT NULL,
    initiating_session uuid NOT NULL,
    old_holder uuid NOT NULL CHECK(old_holder<>subject),
    old_admission uuid NOT NULL,
    operation text COLLATE pg_catalog."C" NOT NULL CHECK(operation='hold_replace'),
    key_digest bytea NOT NULL CHECK(octet_length(key_digest)=32),
    intent_version smallint NOT NULL CHECK(intent_version=1),
    intent_digest bytea NOT NULL CHECK(octet_length(intent_digest)=32),
    old_booking uuid NOT NULL,
    old_snapshot uuid NOT NULL,
    new_booking uuid NOT NULL CHECK(new_booking<>old_booking),
    new_snapshot uuid NOT NULL CHECK(new_snapshot<>old_snapshot),
    old_ttl timestamptz NOT NULL CHECK(isfinite(old_ttl)),
    candidate_ttl timestamptz NOT NULL CHECK(isfinite(candidate_ttl) AND candidate_ttl>old_ttl),
    game tstzrange NOT NULL CHECK(NOT isempty(game) AND lower_inc(game) AND NOT upper_inc(game)
                    AND NOT lower_inf(game) AND NOT upper_inf(game) AND isfinite(lower(game)) AND isfinite(upper(game))),
    resources uuid[] NOT NULL CHECK(cardinality(resources)=2 AND array_dims(resources)='[1:2]'
                    AND array_position(resources,NULL) IS NULL AND resources[1]<>resources[2]),
    old_req uuid[] NOT NULL CHECK(cardinality(old_req)=2 AND array_dims(old_req)='[1:2]'
                    AND array_position(old_req,NULL) IS NULL AND old_req[1]<>old_req[2]),
    new_req uuid[] NOT NULL CHECK(cardinality(new_req)=2 AND array_dims(new_req)='[1:2]'
                    AND array_position(new_req,NULL) IS NULL AND new_req[1]<>new_req[2] AND NOT (new_req && old_req)),
    old_alloc uuid[] NOT NULL CHECK(cardinality(old_alloc)=2 AND array_dims(old_alloc)='[1:2]'
                    AND array_position(old_alloc,NULL) IS NULL AND old_alloc[1]<>old_alloc[2]),
    new_alloc uuid[] NOT NULL CHECK(cardinality(new_alloc)=2 AND array_dims(new_alloc)='[1:2]'
                    AND array_position(new_alloc,NULL) IS NULL AND new_alloc[1]<>new_alloc[2] AND NOT (new_alloc && old_alloc)),
    pads integer[] NOT NULL CHECK(cardinality(pads)=4 AND array_dims(pads)='[1:4]' AND array_position(pads,NULL) IS NULL
                    AND pads[1] BETWEEN 0 AND 86400 AND pads[2] BETWEEN 0 AND 86400
                    AND pads[3] BETWEEN 0 AND 86400 AND pads[4] BETWEEN 0 AND 86400)
);

CREATE TABLE migo_c3b2c1_guard.stamp (
    command_xid xid8 NOT NULL REFERENCES migo_c3b2c1_guard.witness(command_xid) ON DELETE RESTRICT,
    effect_kind text COLLATE pg_catalog."C" NOT NULL,
    ordinal integer NOT NULL CHECK((effect_kind IN ('old_alloc','new_req','new_alloc') AND ordinal IN (1,2))
        OR (effect_kind IN ('old_root','new_root','new_snapshot','receipt') AND ordinal=0)),
    entity uuid NOT NULL,
    CONSTRAINT c3b2c1_stamp_key PRIMARY KEY(command_xid,effect_kind,ordinal)
);
REVOKE ALL ON TABLE migo_c3b2c1_guard.witness,migo_c3b2c1_guard.stamp FROM PUBLIC;
ALTER TABLE migo_c3b2c1_guard.witness ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c3b2c1_guard.witness FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_c3b2c1_guard.stamp ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_c3b2c1_guard.stamp FORCE ROW LEVEL SECURITY;

-- Даже собственник работает под явной FORCE RLS. Нет общей UPDATE/DELETE policy для bootstrap owner.
CREATE POLICY fixture_owner_read ON migo_c3b2c1_guard.witness FOR SELECT TO migo_owner
    USING (command_xid=pg_current_xact_id_if_assigned() AND tenant=migo_catalog.tenant_scope());
CREATE POLICY fixture_owner_arm ON migo_c3b2c1_guard.witness FOR INSERT TO migo_owner
    WITH CHECK (command_xid=pg_current_xact_id_if_assigned() AND tenant=migo_catalog.tenant_scope());
CREATE POLICY fixture_owner_stamp ON migo_c3b2c1_guard.stamp FOR INSERT TO migo_owner
    WITH CHECK (command_xid=pg_current_xact_id_if_assigned() AND EXISTS
        (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=stamp.command_xid AND w.tenant=migo_catalog.tenant_scope()));

-- Единая проекция ожидаемых exact edges: BEFORE, AFTER и финальная closure используют одни и те же связи.
CREATE FUNCTION migo_c3b2c1_guard.expected(w migo_c3b2c1_guard.witness)
RETURNS TABLE(effect_kind text,ordinal int,entity uuid,shape jsonb)
LANGUAGE sql STABLE STRICT SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    WITH s AS (
        SELECT i,CASE i WHEN 1 THEN 'court' ELSE 'coach' END AS kind,
               (w.pads)[2*i-1] AS before_s,(w.pads)[2*i] AS after_s,
               tstzrange(lower(w.game)-make_interval(secs=>(w.pads)[2*i-1]),
                         upper(w.game)+make_interval(secs=>(w.pads)[2*i]),'[)') AS during
        FROM generate_series(1,2) i
    ), side AS (
        SELECT * FROM (VALUES (true,w.old_booking,w.old_snapshot,w.old_req,w.old_alloc,'old','released'),
                              (false,w.new_booking,w.new_snapshot,w.new_req,w.new_alloc,'new','held'))
             v(is_old,booking,snapshot,req,alloc,prefix,allocation_state)
    )
    SELECT 'old_root',0,w.old_booking,jsonb_build_object(
        'tenant_id',w.tenant,'id',w.old_booking,'current_snapshot_id',w.old_snapshot,'state','expired','expires_at',w.old_ttl,
        'holder_account_id',w.old_holder,'holder_admission_id',w.old_admission,'holder_venue_id',w.venue)
    UNION ALL SELECT 'new_root',0,w.new_booking,jsonb_build_object(
        'tenant_id',w.tenant,'id',w.new_booking,'current_snapshot_id',w.new_snapshot,'state','held','expires_at',w.candidate_ttl,
        'holder_account_id',w.subject,'holder_admission_id',w.admission,'holder_venue_id',w.venue,'expired_at',NULL::timestamptz)
    UNION ALL SELECT prefix||'_snapshot',0,snapshot,jsonb_build_object(
        'tenant_id',w.tenant,'booking_id',booking,'id',snapshot,'venue_id',w.venue,'game',w.game,'coach_required',true,'version',1)
        FROM side
    UNION ALL SELECT prefix||'_req',s.i,req[s.i],jsonb_build_object(
        'tenant_id',w.tenant,'booking_id',booking,'snapshot_id',snapshot,'id',req[s.i],'venue_id',w.venue,'kind',s.kind,
        'game',w.game,'buffer_before_seconds',s.before_s,'buffer_after_seconds',s.after_s,'during',s.during)
        FROM side CROSS JOIN s
    UNION ALL SELECT prefix||'_alloc',s.i,alloc[s.i],jsonb_build_object(
        'tenant_id',w.tenant,'booking_id',booking,'snapshot_id',snapshot,'id',alloc[s.i],'venue_id',w.venue,'kind',s.kind,
        'resource_id',(w.resources)[s.i],'during',s.during,'state',allocation_state,'requirement_id',req[s.i])
        FROM side CROSS JOIN s
    UNION ALL SELECT 'receipt',0,w.new_booking,jsonb_build_object(
        'tenant_id',w.tenant,'subject_id',w.subject,'venue_id',w.venue,'admission_id',w.admission,'operation',w.operation,
        'key_digest',w.key_digest,'intent_version',w.intent_version,'intent_digest',w.intent_digest,
        'booking_id',w.new_booking,'snapshot_id',w.new_snapshot,'outcome','replacement_held');
$$;

CREATE FUNCTION migo_c3b2c1_guard.row_gate() RETURNS trigger
LANGUAGE plpgsql VOLATILE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    arm migo_c3b2c1_guard.witness;
    phase text;
    data jsonb;
    exact record;
BEGIN
    IF SESSION_USER<>'migo_bootstrap' OR CURRENT_USER<>'migo_owner' THEN
        RAISE insufficient_privilege USING MESSAGE='C3B2C1 owner fixture only';
    END IF;
    SELECT w.* INTO arm FROM migo_c3b2c1_guard.witness w
      WHERE w.command_xid=pg_current_xact_id_if_assigned();
    IF NOT FOUND THEN
        RAISE check_violation USING CONSTRAINT='c3b2c1_unarmed',MESSAGE='C3B2C1 native witness is required before DML';
    END IF;

    phase:=CASE
        WHEN TG_TABLE_SCHEMA='migo_booking' AND TG_TABLE_NAME='booking' AND TG_OP='UPDATE' THEN 'old_root'
        WHEN TG_TABLE_SCHEMA='migo_booking' AND TG_TABLE_NAME='booking' AND TG_OP='INSERT' THEN 'new_root'
        WHEN TG_TABLE_SCHEMA='migo_booking' AND TG_TABLE_NAME='booking_snapshot' AND TG_OP='INSERT' THEN 'new_snapshot'
        WHEN TG_TABLE_SCHEMA='migo_booking' AND TG_TABLE_NAME='snapshot_requirement' AND TG_OP='INSERT' THEN 'new_req'
        WHEN TG_TABLE_SCHEMA='migo_booking' AND TG_TABLE_NAME='allocation' AND TG_OP='UPDATE' THEN 'old_alloc'
        WHEN TG_TABLE_SCHEMA='migo_booking' AND TG_TABLE_NAME='allocation' AND TG_OP='INSERT' THEN 'new_alloc'
        WHEN TG_TABLE_SCHEMA='migo_hold_history' AND TG_TABLE_NAME='receipt' AND TG_OP='INSERT' THEN 'receipt'
    END;
    IF phase IS NULL THEN
        RAISE check_violation USING CONSTRAINT='c3b2c1_wrong_edge',MESSAGE='C3B2C1 bounded fixture operation required';
    END IF;
    data:=to_jsonb(NEW);
    SELECT e.ordinal,e.entity INTO exact FROM migo_c3b2c1_guard.expected(arm) e
      WHERE e.effect_kind=phase AND data @> CASE WHEN TG_WHEN='BEFORE' AND phase='new_req'
                                               THEN e.shape-'during' ELSE e.shape END;
    IF NOT FOUND THEN
        RAISE check_violation USING CONSTRAINT='c3b2c1_wrong_edge',MESSAGE='C3B2C1 exact fixture edge required';
    END IF;
    IF phase='old_root' THEN
        IF OLD.state<>'held' OR OLD.expired_at IS NOT NULL OR OLD.expires_at>clock_timestamp()
           OR (to_jsonb(OLD)-ARRAY['state','expired_at','allocation_state']) IS DISTINCT FROM
              (data-ARRAY['state','expired_at','allocation_state'])
           OR (TG_WHEN='AFTER' AND (NEW.expired_at IS NULL OR NEW.expired_at<OLD.expires_at)) THEN
            RAISE check_violation USING CONSTRAINT='c3b2c1_wrong_edge',MESSAGE='C3B2C1 old root transition is not exact';
        END IF;
    ELSIF phase='old_alloc' THEN
        IF OLD.state<>'held' OR (to_jsonb(OLD)-'state') IS DISTINCT FROM (data-'state') THEN
            RAISE check_violation USING CONSTRAINT='c3b2c1_wrong_edge',MESSAGE='C3B2C1 old allocation transition is not exact';
        END IF;
    END IF;
    IF TG_WHEN='AFTER' THEN
        INSERT INTO migo_c3b2c1_guard.stamp(command_xid,effect_kind,ordinal,entity)
            VALUES (arm.command_xid,phase,exact.ordinal,exact.entity);
    END IF;
    RETURN NEW;
END;
$$;

-- Actual graph, explicit columns only. Stamp matches the full XID; xmin is a separate check on these
-- exact tuples in one supported top-level transaction, not a historical identity or wraparound claim.
CREATE FUNCTION migo_c3b2c1_guard.closed_graph(wanted xid8) RETURNS boolean
LANGUAGE sql STABLE STRICT SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
    WITH w AS MATERIALIZED (
        SELECT z.* FROM migo_c3b2c1_guard.witness z
        WHERE z.command_xid=wanted AND wanted=pg_current_xact_id_if_assigned()
    ), want AS MATERIALIZED (
        SELECT e.* FROM w CROSS JOIN LATERAL migo_c3b2c1_guard.expected(w) e
    ), observed AS MATERIALIZED (
        SELECT 'root' AS kind,b.id AS entity,b.xmin AS written,jsonb_build_object(
            'tenant_id',b.tenant_id,'id',b.id,'current_snapshot_id',b.current_snapshot_id,'state',b.state,
            'expires_at',b.expires_at,'expired_at',b.expired_at,'holder_account_id',b.holder_account_id,
            'holder_admission_id',b.holder_admission_id,'holder_venue_id',b.holder_venue_id) AS shape
        FROM w JOIN migo_booking.booking b ON b.tenant_id=w.tenant AND b.id IN (w.old_booking,w.new_booking)
        UNION ALL SELECT 'snapshot',s.id,s.xmin,jsonb_build_object(
            'tenant_id',s.tenant_id,'booking_id',s.booking_id,'id',s.id,'venue_id',s.venue_id,'game',s.game,
            'coach_required',s.coach_required,'version',s.version)
        FROM w JOIN migo_booking.booking_snapshot s ON s.tenant_id=w.tenant AND
            (s.booking_id,s.id) IN ((w.old_booking,w.old_snapshot),(w.new_booking,w.new_snapshot))
        UNION ALL SELECT 'req',r.id,r.xmin,jsonb_build_object(
            'tenant_id',r.tenant_id,'booking_id',r.booking_id,'snapshot_id',r.snapshot_id,'id',r.id,
            'venue_id',r.venue_id,'kind',r.kind,'game',r.game,'buffer_before_seconds',r.buffer_before_seconds,
            'buffer_after_seconds',r.buffer_after_seconds,'during',r.during)
        FROM w JOIN migo_booking.snapshot_requirement r ON r.tenant_id=w.tenant AND
            (r.booking_id,r.snapshot_id) IN ((w.old_booking,w.old_snapshot),(w.new_booking,w.new_snapshot))
        UNION ALL SELECT 'alloc',a.id,a.xmin,jsonb_build_object(
            'tenant_id',a.tenant_id,'booking_id',a.booking_id,'snapshot_id',a.snapshot_id,'id',a.id,
            'venue_id',a.venue_id,'kind',a.kind,'resource_id',a.resource_id,'during',a.during,'state',a.state,'requirement_id',a.requirement_id)
        FROM w JOIN migo_booking.allocation a ON a.tenant_id=w.tenant AND
            (a.booking_id,a.snapshot_id) IN ((w.old_booking,w.old_snapshot),(w.new_booking,w.new_snapshot))
        UNION ALL SELECT 'receipt',r.booking_id,r.xmin,jsonb_build_object(
            'tenant_id',r.tenant_id,'subject_id',r.subject_id,'venue_id',r.venue_id,'admission_id',r.admission_id,
            'operation',r.operation,'key_digest',r.key_digest,'intent_version',r.intent_version,'intent_digest',r.intent_digest,
            'booking_id',r.booking_id,'snapshot_id',r.snapshot_id,'outcome',r.outcome)
        FROM w JOIN migo_hold_history.receipt r ON (r.tenant_id,r.subject_id,r.operation,r.key_digest)=
            (w.tenant,w.subject,w.operation,w.key_digest)
    ), stamped AS MATERIALIZED (
        SELECT s.effect_kind,s.ordinal,s.entity FROM migo_c3b2c1_guard.stamp s WHERE s.command_xid=wanted
    )
    SELECT (SELECT count(*) FROM w)=1 AND (SELECT count(*) FROM want)=13 AND (SELECT count(*) FROM observed)=13
       AND (SELECT count(*) FROM stamped)=10
       AND NOT EXISTS (
         SELECT FROM want e WHERE NOT EXISTS (
            SELECT FROM observed a WHERE a.entity=e.entity
              AND a.kind=regexp_replace(e.effect_kind,'^(old|new)_','') AND a.shape @> e.shape
              AND (e.effect_kind IN ('old_req','old_snapshot') OR a.written=wanted::xid)
              AND (e.effect_kind<>'old_root' OR (a.shape->>'expired_at')::timestamptz >= (a.shape->>'expires_at')::timestamptz)
         ) OR (e.effect_kind NOT IN ('old_req','old_snapshot') AND NOT EXISTS (
            SELECT FROM stamped s WHERE (s.effect_kind,s.ordinal,s.entity)=(e.effect_kind,e.ordinal,e.entity)
         ))
       );
$$;

CREATE FUNCTION migo_c3b2c1_guard.commit_guard() RETURNS trigger
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    changed int;
BEGIN
    IF NOT migo_c3b2c1_guard.closed_graph(NEW.command_xid) THEN
        RAISE check_violation USING CONSTRAINT='c3b2c1_incomplete',MESSAGE='C3B2C1 mandatory closed graph not proved';
    END IF;
    IF NEW.candidate_ttl<=clock_timestamp() THEN
        RAISE check_violation USING CONSTRAINT='c3b2c1_candidate_expired',MESSAGE='C3B2C1 candidate expired before its guard';
    END IF;
    DELETE FROM migo_c3b2c1_guard.stamp WHERE command_xid=NEW.command_xid;
    GET DIAGNOSTICS changed=ROW_COUNT;
    IF changed<>10 THEN
        RAISE check_violation USING CONSTRAINT='c3b2c1_incomplete',MESSAGE='C3B2C1 exact private cleanup required';
    END IF;
    DELETE FROM migo_c3b2c1_guard.witness WHERE command_xid=NEW.command_xid;
    IF NOT FOUND THEN
        RAISE check_violation USING CONSTRAINT='c3b2c1_incomplete',MESSAGE='C3B2C1 exact private cleanup required';
    END IF;
    RETURN NULL;
END;
$$;

REVOKE ALL ON ALL FUNCTIONS IN SCHEMA migo_c3b2c1_guard FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_c3b2c1_guard,migo_booking,migo_hold_history TO migo_c3b2c1_cleanup;
GRANT EXECUTE ON FUNCTION migo_c3b2c1_guard.expected(migo_c3b2c1_guard.witness),
    migo_c3b2c1_guard.closed_graph(xid8) TO migo_c3b2c1_cleanup;

GRANT SELECT (command_xid,tenant,venue,subject,admission,initiating_session,old_holder,old_admission,operation,key_digest,intent_version,intent_digest,old_booking,old_snapshot,new_booking,new_snapshot,old_ttl,candidate_ttl,game,resources,old_req,new_req,old_alloc,new_alloc,pads) ON migo_c3b2c1_guard.witness TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_read ON migo_c3b2c1_guard.witness FOR SELECT TO migo_c3b2c1_cleanup USING (command_xid = pg_current_xact_id_if_assigned());
GRANT DELETE ON migo_c3b2c1_guard.witness TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_cleanup ON migo_c3b2c1_guard.witness FOR DELETE TO migo_c3b2c1_cleanup USING (command_xid = pg_current_xact_id_if_assigned());
GRANT SELECT (command_xid,effect_kind,ordinal,entity) ON migo_c3b2c1_guard.stamp TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_read ON migo_c3b2c1_guard.stamp FOR SELECT TO migo_c3b2c1_cleanup USING (command_xid = pg_current_xact_id_if_assigned());
GRANT DELETE ON migo_c3b2c1_guard.stamp TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_cleanup ON migo_c3b2c1_guard.stamp FOR DELETE TO migo_c3b2c1_cleanup USING (command_xid = pg_current_xact_id_if_assigned());
GRANT SELECT (tenant_id,id,current_snapshot_id,state,expires_at,expired_at,holder_account_id,holder_admission_id,holder_venue_id,xmin) ON migo_booking.booking TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_read ON migo_booking.booking FOR SELECT TO migo_c3b2c1_cleanup
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
      AND booking.tenant_id=w.tenant AND booking.holder_venue_id=w.venue AND
         (booking.id,booking.current_snapshot_id) IN ((w.old_booking,w.old_snapshot),(w.new_booking,w.new_snapshot))));
GRANT SELECT (tenant_id,booking_id,id,venue_id,game,coach_required,version,xmin) ON migo_booking.booking_snapshot TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_read ON migo_booking.booking_snapshot FOR SELECT TO migo_c3b2c1_cleanup
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
      AND booking_snapshot.tenant_id=w.tenant AND booking_snapshot.venue_id=w.venue AND
         (booking_snapshot.booking_id,booking_snapshot.id) IN ((w.old_booking,w.old_snapshot),(w.new_booking,w.new_snapshot))));
GRANT SELECT (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds,during,xmin) ON migo_booking.snapshot_requirement TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_read ON migo_booking.snapshot_requirement FOR SELECT TO migo_c3b2c1_cleanup
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
      AND snapshot_requirement.tenant_id=w.tenant AND snapshot_requirement.venue_id=w.venue AND
         (((snapshot_requirement.booking_id,snapshot_requirement.snapshot_id)=(w.old_booking,w.old_snapshot)
             AND snapshot_requirement.id=ANY(w.old_req))
          OR ((snapshot_requirement.booking_id,snapshot_requirement.snapshot_id)=(w.new_booking,w.new_snapshot)
             AND snapshot_requirement.id=ANY(w.new_req)))));
GRANT SELECT (tenant_id,id,booking_id,snapshot_id,requirement_id,venue_id,kind,resource_id,during,state,xmin) ON migo_booking.allocation TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_read ON migo_booking.allocation FOR SELECT TO migo_c3b2c1_cleanup
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
      AND allocation.tenant_id=w.tenant AND allocation.venue_id=w.venue AND
         (((allocation.booking_id,allocation.snapshot_id)=(w.old_booking,w.old_snapshot) AND allocation.id=ANY(w.old_alloc))
          OR ((allocation.booking_id,allocation.snapshot_id)=(w.new_booking,w.new_snapshot) AND allocation.id=ANY(w.new_alloc)))));
GRANT SELECT (tenant_id,subject_id,venue_id,admission_id,operation,key_digest,intent_version,intent_digest,booking_id,snapshot_id,outcome,xmin) ON migo_hold_history.receipt TO migo_c3b2c1_cleanup;
CREATE POLICY c3b2c1_read ON migo_hold_history.receipt FOR SELECT TO migo_c3b2c1_cleanup
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=pg_current_xact_id_if_assigned()
      AND (receipt.tenant_id,receipt.subject_id,receipt.venue_id,receipt.admission_id,receipt.operation,
          receipt.key_digest,receipt.booking_id,receipt.snapshot_id)=
          (w.tenant,w.subject,w.venue,w.admission,w.operation,w.key_digest,w.new_booking,w.new_snapshot)));

CREATE CONSTRAINT TRIGGER c3b2c1_witness_commit AFTER INSERT ON migo_c3b2c1_guard.witness
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.commit_guard();

-- Первый BEFORE предшествует native D3/D6 guards. AFTER читает только реальный результат этих guards.
CREATE TRIGGER c3b2c1_before BEFORE INSERT OR UPDATE OR DELETE ON migo_booking.booking
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_after AFTER INSERT OR UPDATE OR DELETE ON migo_booking.booking
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_before BEFORE INSERT OR UPDATE OR DELETE ON migo_booking.booking_snapshot
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_after AFTER INSERT OR UPDATE OR DELETE ON migo_booking.booking_snapshot
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_before BEFORE INSERT OR UPDATE OR DELETE ON migo_booking.snapshot_requirement
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_after AFTER INSERT OR UPDATE OR DELETE ON migo_booking.snapshot_requirement
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_before BEFORE INSERT OR UPDATE OR DELETE ON migo_booking.allocation
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_after AFTER INSERT OR UPDATE OR DELETE ON migo_booking.allocation
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_before BEFORE INSERT OR UPDATE OR DELETE ON migo_hold_history.receipt
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
CREATE TRIGGER c3b2c1_after AFTER INSERT OR UPDATE OR DELETE ON migo_hold_history.receipt
    FOR EACH ROW EXECUTE FUNCTION migo_c3b2c1_guard.row_gate();
