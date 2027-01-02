-- LocalClub with personal D2 accounts only. Append-only club rule, site-specific decisions.
CREATE TABLE club.dispute_policy (
    tenant int NOT NULL, tenant_id uuid NOT NULL, revision int NOT NULL CHECK(revision>0),
    finance boolean NOT NULL, account_id uuid NOT NULL REFERENCES club.d2_account(account_id),
    session_id uuid NOT NULL, changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,revision),
    FOREIGN KEY(tenant,tenant_id) REFERENCES migo_c1_read.tenant_state(tenant,tenant_id),
    FOREIGN KEY(tenant_id,session_id) REFERENCES migo_session_store.verified_session(tenant_id,session_id)
);
ALTER TABLE club.dispute_policy ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.dispute_policy FORCE ROW LEVEL SECURITY;
GRANT SELECT(tenant,tenant_id,revision,finance) ON club.dispute_policy TO club_history_reader;
CREATE POLICY dispute_policy_read ON club.dispute_policy FOR SELECT TO club_history_reader
    USING (tenant::text=current_setting('club.tenant',true)
       AND tenant_id::text=current_setting('migo.tenant_id',true));

CREATE FUNCTION club.dispute_rights(t int,v int)
RETURNS TABLE(revision int,finance boolean,permitted boolean)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT coalesce(p.revision,0),coalesce(p.finance,false),
           club.actor()='owner' OR coalesce(p.finance,false)
    FROM (SELECT 1) seed LEFT JOIN (
        SELECT h.revision,h.finance FROM club.dispute_policy h
        WHERE h.tenant=t ORDER BY h.revision DESC LIMIT 1
    ) p ON true
    WHERE club.allowed(t,v) AND club.actor() IN ('owner','finance')
      AND club.staff_id()>0 AND club.staff_session_ok(club.actor()='owner')
      AND EXISTS(SELECT FROM club.d2_binding() d
          WHERE d.tenant_id::text=current_setting('migo.tenant_id',true)
            AND d.account_id::text=current_setting('migo.session_subject_id',true))
$$;
ALTER FUNCTION club.dispute_rights(int,int) OWNER TO club_history_reader;
REVOKE ALL ON FUNCTION club.dispute_rights(int,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.dispute_rights(int,int) TO club_runtime,club_reports;

GRANT INSERT(tenant,tenant_id,revision,finance,account_id,session_id) ON club.dispute_policy TO club_runtime;
CREATE POLICY dispute_policy_write ON club.dispute_policy FOR INSERT TO club_runtime
    WITH CHECK (club.actor()='owner' AND club.staff_session_ok(true)
        AND EXISTS(SELECT FROM club.dispute_rights(tenant,current_setting('club.venue',true)::int) r
                   WHERE r.revision+1=dispute_policy.revision)
        AND EXISTS(SELECT FROM club.d2_binding() d
            WHERE (d.tenant_id,d.account_id,d.session_id)=
                  (dispute_policy.tenant_id,dispute_policy.account_id,dispute_policy.session_id)));

-- Moving a paid booking can leave its hour, price and payment order intact.
-- Only expose the last move revision to the evidence function. Keep raw
-- command receipts behind the reporting role and its existing site policy.
CREATE FUNCTION club.dispute_move_version(t int,v int,entry_key uuid)
RETURNS int LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT r.version FROM club.receipt r
    WHERE (r.tenant,r.venue,r.entry_id)=(t,v,entry_key) AND r.action='move'
      AND club.scoped(t,v) AND club.actor() IN ('owner','finance')
    ORDER BY r.version DESC LIMIT 1
$$;
ALTER FUNCTION club.dispute_move_version(int,int,uuid) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.dispute_move_version(int,int,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.dispute_move_version(int,int,uuid) TO club_payments;

-- The event tables are append-only. Even another issue of the same kind at
-- the same instant invalidates an earlier review. No event IDs leave this role.
CREATE FUNCTION club.dispute_evidence(t int,v int,k text,entry_key uuid,item_key uuid)
RETURNS bytea LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    WITH charge(digest) AS (
    SELECT sha256(convert_to(jsonb_build_array(o.id,o.revision,o.state,o.closed,o.disputed,o.held,o.returned,
        (SELECT count(*) FROM club.payment_issue p WHERE (p.tenant,p.venue,p.order_id)=(t,v,o.id)),
        (SELECT count(*) FROM club.payment_event p WHERE (p.tenant,p.venue,p.order_id)=(t,v,o.id)),
        (SELECT count(*) FROM club.refund_event p WHERE (p.tenant,p.venue,p.order_id)=(t,v,o.id)),
        (SELECT count(*) FROM club.cash_event p WHERE (p.tenant,p.venue,p.order_id)=(t,v,o.id))
    )::text,'UTF8'))
    FROM club.payment_order o
    WHERE club.scoped(t,v) AND (o.tenant,o.venue,o.kind,o.entry_id,o.item_id)=(t,v,k,entry_key,item_key)
    ), transfer AS MATERIALIZED (
        SELECT CASE WHEN k='booking' THEN club.dispute_move_version(t,v,entry_key) END AS revision
    )
    -- Unmoved bookings and individual seats keep their original decision.
    -- A missing payment order must not suppress a move of a disputed booking.
    SELECT CASE WHEN m.revision IS NULL THEN c.digest
                ELSE sha256(convert_to(jsonb_build_array('move',m.revision,c.digest)::text,'UTF8')) END
    FROM transfer m LEFT JOIN charge c ON true
$$;
ALTER FUNCTION club.dispute_evidence(int,int,text,uuid,uuid) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.dispute_evidence(int,int,text,uuid,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.dispute_evidence(int,int,text,uuid,uuid) TO club_reports;

-- Resolve one public booking or historical seat in the same projections as
-- the reports. The owner sees no amounts, provider identifiers or order keys.
CREATE FUNCTION club.dispute_snapshot(t int,v int,game_slot timestamptz,entry_ref bigint,seat bigint)
RETURNS TABLE(reason text,flagged bigint,stamp bytea)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp SET timezone = 'UTC' AS $$
    WITH admitted AS MATERIALIZED (
        SELECT FROM club.dispute_rights(t,v) WHERE permitted AND entry_ref>0 AND seat>=0
    ), selected AS MATERIALIZED (
        SELECT 'booking' AS kind,b.entry_key,b.entry_key AS item_key,b.amount,b.state,b.payment_state,b.provider,b.reason
        FROM club.booking_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref-1) b
        WHERE seat=0 AND b.slot=game_slot AND b.ref=entry_ref AND EXISTS(SELECT FROM admitted)
        UNION ALL
        SELECT 'seat',s.entry_key,s.item_key,s.amount,s.state,s.payment_state,s.provider,s.reason
        FROM club.seat_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref,seat-1) s
        WHERE seat>0 AND s.slot=game_slot AND s.ref=entry_ref AND s.seat_no=seat AND EXISTS(SELECT FROM admitted)
    )
    SELECT coalesce(r.reason,'receipt'),c.flagged,
        sha256(convert_to(jsonb_build_array(t,v,game_slot,entry_ref,seat,to_jsonb(r),c.documents,
            club.dispute_evidence(t,v,r.kind,r.entry_key,r.item_key))::text,'UTF8'))
    FROM selected r CROSS JOIN LATERAL (
        SELECT count(d.reason) AS flagged,jsonb_agg(to_jsonb(d) ORDER BY d.ordinal) AS documents
        FROM club.order_cash(t,v,r.kind,r.entry_key,r.item_key) d
    ) c WHERE r.reason IS NOT NULL OR c.flagged>0
$$;
ALTER FUNCTION club.dispute_snapshot(int,int,timestamptz,bigint,bigint) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.dispute_snapshot(int,int,timestamptz,bigint,bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.dispute_snapshot(int,int,timestamptz,bigint,bigint) TO club_runtime;

CREATE TABLE club.dispute_decision (
    tenant int NOT NULL, venue int NOT NULL, tenant_id uuid NOT NULL,
    entry_ref bigint NOT NULL CHECK(entry_ref>0), seat bigint NOT NULL CHECK(seat>=0),
    slot timestamptz NOT NULL, stamp bytea NOT NULL CHECK(octet_length(stamp)=32),
    reason text NOT NULL, flagged bigint NOT NULL CHECK(flagged>=0),
    decision text NOT NULL CHECK(decision IN ('reconciled','duplicate','corrected')),
    rule int NOT NULL CHECK(rule>=0), actor text NOT NULL CHECK(actor IN ('owner','finance')),
    staff_id int NOT NULL, account_id uuid NOT NULL REFERENCES club.d2_account(account_id),
    session_id uuid NOT NULL, recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    sequence int NOT NULL CHECK(sequence>0),
    PRIMARY KEY(tenant,venue,entry_ref,seat,sequence),
    UNIQUE(tenant,venue,entry_ref,seat,stamp),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id),
    FOREIGN KEY(tenant,tenant_id) REFERENCES migo_c1_read.tenant_state(tenant,tenant_id),
    FOREIGN KEY(tenant_id,session_id) REFERENCES migo_session_store.verified_session(tenant_id,session_id)
);
ALTER TABLE club.dispute_decision ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.dispute_decision FORCE ROW LEVEL SECURITY;
GRANT SELECT(tenant,venue,tenant_id,entry_ref,seat,sequence,slot,stamp,reason,flagged,decision,rule,actor,staff_id,recorded_at)
    ON club.dispute_decision TO club_history_reader;
CREATE POLICY dispute_read ON club.dispute_decision FOR SELECT TO club_history_reader
    USING (club.scoped(tenant,venue) AND tenant_id::text=current_setting('migo.tenant_id',true));

CREATE FUNCTION club.dispute_log(t int,v int,entry_ref bigint,seat bigint,prior bigint)
RETURNS TABLE(sequence int,slot timestamptz,stamp bytea,reason text,flagged bigint,decision text,rule int,
              actor text,own boolean,recorded_at timestamptz)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT d.sequence,d.slot,d.stamp,d.reason,d.flagged,d.decision,d.rule,d.actor,
           d.actor=club.actor() AND d.staff_id=club.staff_id(),d.recorded_at
    FROM club.dispute_decision d
    WHERE (d.tenant,d.venue,d.entry_ref,d.seat)=(t,v,$3,$4) AND d.sequence<prior
      AND EXISTS (SELECT FROM club.dispute_rights(t,v) r WHERE r.permitted)
    ORDER BY d.sequence DESC LIMIT 11
$$;
ALTER FUNCTION club.dispute_log(int,int,bigint,bigint,bigint) OWNER TO club_history_reader;
REVOKE ALL ON FUNCTION club.dispute_log(int,int,bigint,bigint,bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.dispute_log(int,int,bigint,bigint,bigint) TO club_runtime;
GRANT INSERT(tenant,venue,tenant_id,entry_ref,seat,sequence,slot,stamp,reason,flagged,decision,rule,actor,
             staff_id,account_id,session_id) ON club.dispute_decision TO club_runtime;
CREATE POLICY dispute_write ON club.dispute_decision FOR INSERT TO club_runtime
    WITH CHECK (actor=club.actor() AND staff_id=club.staff_id() AND club.allowed(tenant,venue)
        AND EXISTS(SELECT FROM club.d2_binding() d
            WHERE (d.tenant_id,d.account_id,d.session_id)=
                  (dispute_decision.tenant_id,dispute_decision.account_id,dispute_decision.session_id))
        AND EXISTS(SELECT FROM club.dispute_rights(tenant,venue) r WHERE r.permitted AND r.revision=rule)
        AND EXISTS(SELECT FROM club.dispute_snapshot(tenant,venue,slot,entry_ref,seat) s
            WHERE (s.stamp,s.reason,s.flagged)=(dispute_decision.stamp,dispute_decision.reason,dispute_decision.flagged))
        AND sequence=1+coalesce((SELECT max(h.sequence)
            FROM club.dispute_log(tenant,venue,entry_ref,seat,2147483648) h),0));
