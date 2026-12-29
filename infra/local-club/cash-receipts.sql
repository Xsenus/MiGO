-- LocalClub only. These observations come from a synthetic cash register.
-- Payment, booking and refund histories are independent and remain untouched.
CREATE TABLE club.cash_event (
    tenant int NOT NULL, venue int NOT NULL, order_id uuid NOT NULL,
    operation text NOT NULL CHECK(operation IN ('sale','refund')),
    request_id uuid NOT NULL, event_id uuid NOT NULL,
    amount bigint NOT NULL CHECK(amount>0), currency text NOT NULL CHECK(currency ~ '^[A-Z]{3}$'),
    outcome text NOT NULL CHECK(outcome IN ('unknown','confirmed','declined')),
    decision text NOT NULL CHECK(decision IN ('applied','ignored','mismatch','conflict','reused')),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,event_id,order_id,operation,request_id,amount,currency,outcome),
    FOREIGN KEY(tenant,venue,order_id) REFERENCES club.payment_order(tenant,venue,id),
    CHECK(operation<>'sale' OR request_id=order_id)
);
CREATE UNIQUE INDEX cash_original ON club.cash_event(tenant,venue,event_id) WHERE decision<>'reused';
CREATE INDEX cash_history ON club.cash_event(tenant,venue,order_id,operation,request_id);
CREATE UNIQUE INDEX cash_final ON club.cash_event(tenant,venue,order_id,operation,request_id)
    WHERE decision='applied' AND outcome<>'unknown';
ALTER TABLE club.cash_event ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.cash_event FORCE ROW LEVEL SECURITY;
CREATE POLICY scoped_cash ON club.cash_event TO club_payments
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
GRANT SELECT, INSERT ON club.cash_event TO club_payments;

-- One sale per confirmed order and one return per settled part. Repeated
-- acknowledgements cannot multiply amounts. A missing proof blocks input.
CREATE FUNCTION club.cash_expected(t int,v int,p_order uuid)
RETURNS TABLE(operation text,request_id uuid,amount bigint,created timestamptz,proven boolean)
LANGUAGE sql STABLE SET search_path = pg_catalog, club AS $$
    WITH paid AS (
        SELECT o.*,EXISTS (
            SELECT FROM club.payment_event e
            WHERE (e.tenant,e.venue,e.order_id)=(t,v,p_order) AND e.outcome='confirmed'
              AND e.decision IN ('applied','late') AND
                (e.provider,e.environment,e.merchant,e.provider_payment,e.amount,e.currency)=
                (o.provider,o.environment,o.merchant,o.provider_payment,o.amount,o.currency)
        ) AS verified
        FROM club.payment_order o WHERE (o.tenant,o.venue,o.id)=(t,v,p_order) AND o.state='confirmed'
    )
    SELECT 'sale',o.id,o.amount,o.created,o.verified FROM paid o
    UNION ALL
    SELECT 'refund',r.request_id,r.amount,r.created,o.verified AND EXISTS (
        SELECT FROM club.refund_event f WHERE (f.tenant,f.venue,f.order_id,f.request_id)=(t,v,p_order,r.request_id)
        AND f.amount=r.amount AND f.provider=o.provider AND f.outcome='confirmed'
    ) FROM paid o JOIN club.refund_part r ON (r.tenant,r.venue,r.order_id)=(t,v,o.id)
    WHERE r.state='confirmed'
$$;
ALTER FUNCTION club.cash_expected(int,int,uuid) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.cash_expected(int,int,uuid) FROM PUBLIC,club_runtime;

CREATE FUNCTION club.record_cash_event(t int,v int,p_env text,p_merchant text,p_order uuid,
    p_kind text,p_request uuid,p_event uuid,p_amount bigint,p_currency text,p_outcome text)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    expected bigint;
    terminal text;
    result text;
BEGIN
    IF club.scoped(t,v) IS NOT TRUE OR p_env IS DISTINCT FROM 'training'
       OR p_merchant IS DISTINCT FROM ('club-'||t::text||'-'||v::text)
       OR p_event IS NULL OR p_event='00000000-0000-0000-0000-000000000000'
       OR p_amount IS NULL OR p_amount<=0 OR p_currency IS NULL OR p_currency !~ '^[A-Z]{3}$'
       OR p_outcome IS NULL OR p_outcome NOT IN ('unknown','confirmed','declined')
    THEN RETURN 'denied'; END IF;

    PERFORM pg_advisory_xact_lock(hashtextextended('club:cash:'||p_merchant||':'||p_event::text,0));
    PERFORM FROM club.payment_order WHERE (tenant,venue,id)=(t,v,p_order) FOR UPDATE;
    IF NOT FOUND THEN RETURN 'denied'; END IF;
    SELECT d.amount INTO expected FROM club.cash_expected(t,v,p_order) d
        WHERE (d.operation,d.request_id)=(p_kind,p_request) AND d.proven;
    IF NOT FOUND THEN RETURN 'denied'; END IF;
    IF EXISTS (SELECT FROM club.cash_event WHERE (tenant,venue,event_id)=(t,v,p_event) AND
         (order_id,operation,request_id,amount,currency,outcome)=
         (p_order,p_kind,p_request,p_amount,p_currency,p_outcome)) THEN RETURN 'duplicate'; END IF;

    SELECT outcome INTO terminal FROM club.cash_event
        WHERE (tenant,venue,order_id,operation,request_id)=(t,v,p_order,p_kind,p_request)
          AND decision='applied' AND outcome<>'unknown';
    result := CASE
        WHEN EXISTS (SELECT FROM club.cash_event WHERE (tenant,venue,event_id)=(t,v,p_event)) THEN 'reused'
        WHEN expected<>p_amount OR p_currency<>'RUB' THEN 'mismatch'
        WHEN terminal=p_outcome OR (terminal IS NOT NULL AND p_outcome='unknown') THEN 'ignored'
        WHEN terminal IS NOT NULL THEN 'conflict'
        ELSE 'applied' END;
    INSERT INTO club.cash_event(tenant,venue,order_id,operation,request_id,event_id,amount,currency,outcome,decision)
        VALUES(t,v,p_order,p_kind,p_request,p_event,p_amount,p_currency,p_outcome,result);
    RETURN result;
END $$;
ALTER FUNCTION club.record_cash_event(int,int,text,text,uuid,text,uuid,uuid,bigint,text,text) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.record_cash_event(int,int,text,text,uuid,text,uuid,uuid,bigint,text,text) FROM PUBLIC,club_runtime;
GRANT EXECUTE ON FUNCTION club.record_cash_event(int,int,text,text,uuid,text,uuid,uuid,bigint,text,text) TO club_payment_input;

-- Keep the original result visible while flagging conflicting evidence.
-- Reuse across two documents requires inspection of both sides.
CREATE FUNCTION club.order_cash(t int,v int,k text,entry_key uuid,item_key uuid)
RETURNS TABLE(ordinal bigint,operation text,amount bigint,status text,reason text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT row_number() OVER (ORDER BY (d.operation='sale') DESC,d.created,d.request_id),d.operation,d.amount,
        coalesce(h.final,CASE WHEN h.waiting THEN 'unknown' ELSE 'pending' END),
        CASE WHEN NOT d.proven THEN 'evidence' WHEN h.reused THEN 'reused'
             WHEN h.conflict THEN 'conflict' WHEN h.mismatch THEN 'mismatch' END
    FROM club.payment_order o CROSS JOIN LATERAL club.cash_expected(t,v,o.id) d
    CROSS JOIN LATERAL (
        SELECT max(e.outcome) FILTER (WHERE e.decision='applied' AND e.outcome<>'unknown') AS final,
               bool_or(e.decision='applied' AND e.outcome='unknown') AS waiting,
               bool_or(e.decision='conflict') AS conflict,bool_or(e.decision='mismatch') AS mismatch,
               bool_or(EXISTS (SELECT FROM club.cash_event x
                    WHERE (x.tenant,x.venue,x.event_id)=(t,v,e.event_id) AND x.decision='reused')) AS reused
        FROM club.cash_event e
        WHERE (e.tenant,e.venue,e.order_id,e.operation,e.request_id)=(t,v,o.id,d.operation,d.request_id)
    ) h
    WHERE club.scoped(t,v) AND (o.tenant,o.venue,o.kind,o.entry_id,o.item_id)=(t,v,k,entry_key,item_key)
$$;
ALTER FUNCTION club.order_cash(int,int,text,uuid,uuid) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.order_cash(int,int,text,uuid,uuid) FROM PUBLIC,club_runtime;
GRANT EXECUTE ON FUNCTION club.order_cash(int,int,text,uuid,uuid) TO club_reports;

CREATE FUNCTION club.finance_cash(t int,v int,game_slot timestamptz,entry_ref bigint,seat bigint)
RETURNS TABLE(price bigint,payment text,matched boolean,ordinal bigint,operation text,amount bigint,status text,reason text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH selected AS MATERIALIZED (
        SELECT 'booking' AS kind,b.entry_key,b.entry_key AS item_key,b.amount,b.payment_state,b.matched
        FROM club.booking_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref-1) b
        WHERE seat=0 AND b.slot=game_slot AND b.ref=entry_ref
        UNION ALL
        SELECT 'seat',s.entry_key,s.item_key,s.amount,s.payment_state,s.matched
        FROM club.seat_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref,seat-1) s
        WHERE seat>0 AND s.slot=game_slot AND s.ref=entry_ref AND s.seat_no=seat
    )
    SELECT r.amount,r.payment_state,r.matched,c.* FROM selected r
    LEFT JOIN LATERAL club.order_cash(t,v,r.kind,r.entry_key,r.item_key) c ON true
    WHERE club.actor()='finance' AND club.allowed(t,v) AND entry_ref>0 AND seat>=0
$$;
ALTER FUNCTION club.finance_cash(int,int,timestamptz,bigint,bigint) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.finance_cash(int,int,timestamptz,bigint,bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.finance_cash(int,int,timestamptz,bigint,bigint) TO club_runtime;
