-- C2A только в derived disposable fixture после exact C1 manifest. Не меняет C1 cleanup/старые ACL.
DO $$
BEGIN
    IF current_database()<>'migo_stand' OR current_user<>'migo_owner' OR session_user<>'migo_bootstrap'
       OR current_setting('listen_addresses')<>'' OR inet_server_addr() IS NOT NULL
       OR current_setting('server_version_num')::int/10000<>18 OR current_setting('session_replication_role')<>'origin'
       OR nullif(current_setting('migo.stand_run',true),'') IS NULL
       OR to_regclass('migo_c3b2c1_guard.witness') IS NULL
       OR NOT EXISTS (
          SELECT FROM pg_trigger t WHERE t.tgrelid='migo_c3b2c1_guard.witness'::regclass
          AND t.tgname='c3b2c1_witness_commit' AND t.tgfoid='migo_c3b2c1_guard.commit_guard()'::regprocedure
          AND t.tgtype=5 AND t.tgdeferrable AND t.tginitdeferred AND t.tgenabled='O' AND NOT t.tgisinternal
          AND t.tgqual IS NULL AND t.tgnargs=0) THEN
        RAISE check_violation USING MESSAGE='C3B2C2A requires exact isolated C1 witness trigger';
    END IF;
END;
$$;

CREATE SCHEMA migo_c3b2c2a_late;
REVOKE ALL ON SCHEMA migo_c3b2c2a_late FROM PUBLIC;
GRANT USAGE ON SCHEMA migo_c1_read,migo_c3b2c1_guard,migo_c3b2c2a_late,migo_catalog,migo_d2_scope,migo_d6b2_fixture,migo_session_store TO migo_c3b2c2a_authority;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_c3b2c2a_authority;
GRANT SELECT (command_xid,tenant,subject,admission,venue,initiating_session) ON migo_c3b2c1_guard.witness TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_c3b2c1_guard.witness FOR SELECT TO migo_c3b2c2a_authority
    USING (witness.command_xid=pg_current_xact_id_if_assigned() AND witness.tenant=migo_catalog.tenant_scope());
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at) ON migo_session_store.verified_session TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_session_store.verified_session FOR SELECT TO migo_c3b2c2a_authority
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w
             WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (verified_session.tenant_id,verified_session.account_id,verified_session.admission_id,verified_session.session_id)=(w.tenant,w.subject,w.admission,w.initiating_session)));
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at) ON migo_session_store.membership_admission TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_session_store.membership_admission FOR SELECT TO migo_c3b2c2a_authority
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w
             WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (membership_admission.tenant_id,membership_admission.account_id,membership_admission.admission_id)=(w.tenant,w.subject,w.admission)));
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d2_scope.venue_admission TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_d2_scope.venue_admission FOR SELECT TO migo_c3b2c2a_authority
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w
             WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (venue_admission.tenant_id,venue_admission.account_id,venue_admission.admission_id,venue_admission.venue_id)=(w.tenant,w.subject,w.admission,w.venue)));
GRANT SELECT (tenant_id,enabled) ON migo_c1_read.tenant_state TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_c1_read.tenant_state FOR SELECT TO migo_c3b2c2a_authority
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w
             WHERE w.command_xid=pg_current_xact_id_if_assigned() AND tenant_state.tenant_id=w.tenant));
GRANT SELECT (tenant_id,account_id,venue_id,active) ON migo_c1_read.venue_grant TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_c1_read.venue_grant FOR SELECT TO migo_c3b2c2a_authority
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w
             WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (venue_grant.tenant_id,venue_grant.account_id,venue_grant.venue_id)=(w.tenant,w.subject,w.venue)));
GRANT SELECT (tenant_id,venue_id) ON migo_c1_read.venue_calendar_projection TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_c3b2c2a_authority
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w
             WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (venue_calendar_projection.tenant_id,venue_calendar_projection.venue_id)=(w.tenant,w.venue)));
GRANT SELECT (tenant_id,account_id,admission_id,venue_id) ON migo_d6b2_fixture.permit TO migo_c3b2c2a_authority;
CREATE POLICY c3b2c2a_original ON migo_d6b2_fixture.permit FOR SELECT TO migo_c3b2c2a_authority
    USING (EXISTS (SELECT FROM migo_c3b2c1_guard.witness w
             WHERE w.command_xid=pg_current_xact_id_if_assigned() AND (permit.tenant_id,permit.account_id,permit.admission_id,permit.venue_id)=(w.tenant,w.subject,w.admission,w.venue)));

-- Отдельная authority, не умеет очищать witness или писать. Значение NEW — только событие native INSERT,
-- текущее состояние обязано всё ещё совпадать с этим tuple; mutable scope не является источником pin.
CREATE FUNCTION migo_c3b2c2a_late.precommit_authority() RETURNS trigger
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE
    pin record;
    checked record;
BEGIN
    IF SESSION_USER<>'migo_bootstrap' OR current_setting('transaction_isolation')<>'read committed'
       OR pg_current_xact_id_if_assigned() IS DISTINCT FROM NEW.command_xid
       OR migo_catalog.tenant_scope() IS DISTINCT FROM NEW.tenant THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2a_witness_scope',MESSAGE='C3B2C2A original native operation not visible';
    END IF;
    SELECT w.tenant,w.subject,w.admission,w.venue,w.initiating_session INTO pin
         FROM migo_c3b2c1_guard.witness w WHERE w.command_xid=NEW.command_xid;
    IF NOT FOUND OR (pin.tenant,pin.subject,pin.admission,pin.venue,pin.initiating_session)
       IS DISTINCT FROM (NEW.tenant,NEW.subject,NEW.admission,NEW.venue,NEW.initiating_session) THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2a_witness_scope',MESSAGE='C3B2C2A original native operation not visible';
    END IF;
    IF migo_session_store.scope_uuid('migo.c3b2c2a_session_id') IS DISTINCT FROM pin.initiating_session THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2a_session_mismatch',MESSAGE='C3B2C2A original session stamp mismatch';
    END IF;

    -- Три различающих SQL условия в одном fresh RC snapshot и один PG clock. Ни admission, ни session
    -- не выводятся из LOCAL; новое членство или ещё живая сессия той же admission не заменяют original.
    WITH seen AS MATERIALIZED (SELECT clock_timestamp() AS t)
    SELECT
      EXISTS(
        SELECT FROM migo_session_store.verified_session j
          JOIN migo_session_store.membership_admission m ON (m.tenant_id,m.account_id,m.admission_id)=
             (j.tenant_id,j.account_id,j.admission_id)
          CROSS JOIN seen
        WHERE (j.tenant_id,j.account_id,j.admission_id,j.session_id)=
             (pin.tenant,pin.subject,pin.admission,pin.initiating_session)
          AND m.revoked_at IS NULL AND j.revoked_at IS NULL AND m.admitted_at<=j.starts_at
          AND j.starts_at<=seen.t AND seen.t<j.expires_at
      ) AS d1,
      EXISTS(
        SELECT FROM migo_d2_scope.venue_admission a
          JOIN migo_c1_read.tenant_state org ON org.tenant_id=a.tenant_id AND org.enabled
          JOIN migo_c1_read.venue_grant g ON (g.tenant_id,g.account_id,g.venue_id)=
             (a.tenant_id,a.account_id,a.venue_id) AND g.active
          JOIN migo_c1_read.venue_calendar_projection v ON (v.tenant_id,v.venue_id)=(a.tenant_id,a.venue_id)
        WHERE (a.tenant_id,a.account_id,a.admission_id,a.venue_id)=(pin.tenant,pin.subject,pin.admission,pin.venue)
      ) AS d2,
      EXISTS(
        SELECT FROM migo_d6b2_fixture.permit p
        WHERE (p.tenant_id,p.account_id,p.admission_id,p.venue_id)=(pin.tenant,pin.subject,pin.admission,pin.venue)
      ) AS hold
    INTO checked;
    IF checked.d1 IS NOT TRUE THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2a_d1_denied',MESSAGE='C3B2C2A original D1 authority is not current';
    END IF;
    IF checked.d2 IS NOT TRUE THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2a_d2_denied',MESSAGE='C3B2C2A exact D2 scope is not current';
    END IF;
    IF checked.hold IS NOT TRUE THEN
        RAISE check_violation USING CONSTRAINT='c3b2c2a_hold_denied',MESSAGE='C3B2C2A exact Hold permit is not current';
    END IF;
    RETURN NULL;
END;
$$;
REVOKE ALL ON FUNCTION migo_c3b2c2a_late.precommit_authority() FROM PUBLIC;
-- PostgreSQL выполняет однотипные события в порядке имён; authority обязан увидеть witness до C1 DELETE.
-- При ошибке порядка проверка не пропускает отсутствие witness: позитивную пару доказывает native тест.
CREATE CONSTRAINT TRIGGER c3b2c0a_authority AFTER INSERT ON migo_c3b2c1_guard.witness
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION migo_c3b2c2a_late.precommit_authority();
