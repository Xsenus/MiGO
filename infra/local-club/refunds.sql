-- Internal, synthetic refunds. The public LocalClub workflow still requests full refunds only.
-- Reserve against the original order; changing an enabled sales route cannot redirect a refund.
ALTER TABLE club.payment_order
    ADD COLUMN held bigint NOT NULL DEFAULT 0 CHECK(held>=0),
    ADD COLUMN returned bigint NOT NULL DEFAULT 0 CHECK(returned>=0),
    ADD CONSTRAINT refund_ceiling CHECK(returned<=amount-held);
GRANT UPDATE(held,returned) ON club.payment_order TO club_payments;

CREATE TABLE club.refund_part (
    tenant int NOT NULL, venue int NOT NULL, order_id uuid NOT NULL, request_id uuid NOT NULL,
    amount bigint NOT NULL CHECK(amount>0), state text NOT NULL DEFAULT 'pending'
      CHECK(state IN ('pending','unknown','confirmed','declined')),
    created timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,venue,request_id),
    UNIQUE (tenant,venue,order_id,request_id),
    FOREIGN KEY(tenant,venue,order_id) REFERENCES club.payment_order(tenant,venue,id)
);
CREATE TABLE club.refund_event (
    tenant int NOT NULL, venue int NOT NULL, order_id uuid NOT NULL, request_id uuid NOT NULL,
    provider text NOT NULL, event_id uuid NOT NULL, amount bigint NOT NULL CHECK(amount>0),
    outcome text NOT NULL CHECK(outcome IN ('unknown','confirmed','declined')),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,provider,event_id),
    FOREIGN KEY(tenant,venue,order_id,request_id) REFERENCES club.refund_part(tenant,venue,order_id,request_id)
);
CREATE INDEX refund_event_order ON club.refund_event(tenant,venue,order_id,request_id);
ALTER TABLE club.refund_part ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.refund_part FORCE ROW LEVEL SECURITY;
ALTER TABLE club.refund_event ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.refund_event FORCE ROW LEVEL SECURITY;
CREATE POLICY scoped_parts ON club.refund_part TO club_payments
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
CREATE POLICY scoped_refund_events ON club.refund_event TO club_payments
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
GRANT SELECT, INSERT, UPDATE(state) ON club.refund_part TO club_payments;
GRANT SELECT, INSERT ON club.refund_event TO club_payments;

-- Call after locking the order. Rebuild the counters from the parts, never from
-- event counts: confirmations may be repeated under different event IDs.
-- New money needs proof for the whole order. An already reserved part can settle
-- on its own evidence even when a different part has since become disputed.
CREATE FUNCTION club.refund_ledger_ok(t int,v int,p_order uuid,p_settling uuid)
RETURNS boolean LANGUAGE sql STABLE SECURITY INVOKER SET search_path = pg_catalog,pg_temp AS $$
    SELECT o.held=parts.reserved AND o.returned=parts.paid_back AND parts.proven
           AND (p_settling IS NULL OR parts.has_target IS TRUE)
    FROM club.payment_order o
    CROSS JOIN LATERAL (
        SELECT coalesce(sum(r.amount) FILTER (WHERE r.state IN ('pending','unknown')),0) AS reserved,
               coalesce(sum(r.amount) FILTER (WHERE r.state='confirmed'),0) AS paid_back,
               bool_or(r.request_id=p_settling) AS has_target,
               coalesce(bool_and(CASE WHEN p_settling IS NOT NULL AND r.request_id<>p_settling THEN true
                   WHEN r.state='pending' THEN events.observations=0
                   ELSE events.observations>0 AND events.consistent AND events.seen END),true) AS proven
        FROM club.refund_part r
        CROSS JOIN LATERAL (
            SELECT count(*) AS observations,
                   bool_and(f.amount=r.amount AND f.provider=o.provider
                            AND f.outcome IN ('unknown',r.state)) AS consistent,
                   bool_or(f.outcome=r.state) AS seen
            FROM club.refund_event f
            WHERE (f.tenant,f.venue,f.order_id,f.request_id)=(t,v,p_order,r.request_id)
              AND (p_settling IS NULL OR r.request_id=p_settling)
        ) events
        WHERE (r.tenant,r.venue,r.order_id)=(t,v,p_order)
    ) parts
    WHERE (o.tenant,o.venue,o.id)=(t,v,p_order) AND club.scoped(t,v)
$$;
ALTER FUNCTION club.refund_ledger_ok(int,int,uuid,uuid) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.refund_ledger_ok(int,int,uuid,uuid) FROM PUBLIC,club_runtime;

-- Only a private probe can issue partial commands. Customers and staff cannot submit a refund amount.
-- A historical decision is not authorization to send another refund. Report the order's
-- current dispute flag under the same lock, only for a matching request.
CREATE FUNCTION club.reserve_refund(t int,v int,p_order uuid,p_request uuid,p_amount bigint,
    OUT decision text, OUT created_now boolean, OUT disputed_now boolean)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    ord club.payment_order%ROWTYPE;
    part club.refund_part%ROWTYPE;
BEGIN
    decision := 'denied';
    created_now := false;
    IF club.scoped(t,v) IS NOT TRUE OR p_request IS NULL OR p_request='00000000-0000-0000-0000-000000000000'
       OR p_amount IS NULL OR p_amount<=0 THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('club:refund:'||t||':'||v||':'||p_request::text,0));
    -- Resolve locks this row before it changes a part. Read the part after the lock
    -- so a retry sees the settlement even if it had to wait for that transaction.
    SELECT * INTO ord FROM club.payment_order WHERE (tenant,venue,id)=(t,v,p_order) FOR UPDATE;
    IF NOT FOUND THEN RETURN; END IF;
    SELECT * INTO part FROM club.refund_part WHERE (tenant,venue,request_id)=(t,v,p_request);
    IF FOUND THEN
        IF (part.order_id,part.amount)=(p_order,p_amount) THEN
            decision := part.state;
            disputed_now := ord.disputed;
        ELSE
            decision := 'reused';
        END IF;
        RETURN;
    END IF;
    IF ord.state<>'confirmed' OR ord.disputed THEN RETURN; END IF;
    IF NOT EXISTS (SELECT FROM club.payment_event WHERE (tenant,venue,order_id)=(t,v,p_order)
            AND (provider,environment,merchant,provider_payment,amount,currency)=
                (ord.provider,ord.environment,ord.merchant,ord.provider_payment,ord.amount,ord.currency)
            AND outcome='confirmed' AND payment_event.decision='applied')
       OR EXISTS (SELECT FROM club.payment_issue WHERE (tenant,venue,order_id)=(t,v,p_order))
    THEN RETURN; END IF;
    IF club.refund_ledger_ok(t,v,p_order,NULL) IS NOT TRUE THEN RETURN; END IF;
    IF p_amount>ord.amount-ord.held-ord.returned THEN decision := 'exceeds'; RETURN; END IF;
    INSERT INTO club.refund_part(tenant,venue,order_id,request_id,amount) VALUES(t,v,p_order,p_request,p_amount);
    UPDATE club.payment_order SET held=held+p_amount WHERE (tenant,venue,id)=(t,v,p_order);
    decision := 'pending';
    created_now := true;
    disputed_now := false;
END $$;
ALTER FUNCTION club.reserve_refund(int,int,uuid,uuid,bigint) OWNER TO club_payments;

CREATE FUNCTION club.resolve_refund(t int,v int,p_order uuid,p_request uuid,p_amount bigint,
    p_provider text,p_env text,p_merchant text,p_payment uuid,p_currency text,p_event uuid,p_outcome text)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    part club.refund_part%ROWTYPE;
    prior club.refund_event%ROWTYPE;
    terminal boolean;
BEGIN
    IF club.scoped(t,v) IS NOT TRUE OR p_event IS NULL OR p_event='00000000-0000-0000-0000-000000000000'
       OR p_outcome IS NULL OR p_outcome NOT IN ('confirmed','unknown','declined')
       OR p_provider IS NULL OR p_provider NOT IN ('local','yookassa','tbank')
    THEN RETURN 'denied'; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('club:refund-event:'||t||':'||v||':'||p_provider||':'||p_event::text,0));
    PERFORM FROM club.payment_order WHERE (tenant,venue,id)=(t,v,p_order)
        AND (provider,environment,merchant,provider_payment,currency)=(p_provider,p_env,p_merchant,p_payment,p_currency)
        FOR UPDATE;
    IF NOT FOUND THEN RETURN 'denied'; END IF;
    SELECT * INTO part FROM club.refund_part
        WHERE (tenant,venue,order_id,request_id,amount)=(t,v,p_order,p_request,p_amount);
    IF NOT FOUND THEN RETURN 'denied'; END IF;
    SELECT * INTO prior FROM club.refund_event
        WHERE (tenant,venue,provider,event_id)=(t,v,p_provider,p_event);
    IF FOUND THEN
        IF (prior.order_id,prior.request_id,prior.amount,prior.outcome)=(p_order,p_request,p_amount,p_outcome)
        THEN RETURN 'duplicate'; END IF;
    ELSE
        IF part.state IN ('pending','unknown') AND club.refund_ledger_ok(t,v,p_order,p_request) IS NOT TRUE
        THEN RETURN 'denied'; END IF;
        INSERT INTO club.refund_event(tenant,venue,order_id,request_id,provider,event_id,amount,outcome)
        VALUES(t,v,p_order,p_request,p_provider,p_event,p_amount,p_outcome);
        terminal := part.state IN ('confirmed','declined');
        IF part.state=p_outcome OR (terminal AND p_outcome='unknown') THEN RETURN 'ignored'; END IF;
        IF NOT terminal THEN
            UPDATE club.refund_part SET state=p_outcome WHERE (tenant,venue,request_id)=(t,v,p_request);
            IF p_outcome<>'unknown' THEN
                UPDATE club.payment_order SET held=held-p_amount,
                    returned=returned+CASE WHEN p_outcome='confirmed' THEN p_amount ELSE 0 END
                WHERE (tenant,venue,id)=(t,v,p_order);
            END IF;
            RETURN p_outcome;
        END IF;
    END IF;
    -- Neither a contradictory final answer nor reuse of an event may consume/release the amount again.
    UPDATE club.payment_order SET disputed=true WHERE (tenant,venue,id)=(t,v,p_order);
    INSERT INTO club.payment_issue(tenant,venue,order_id,event_id,reason,provider_payment,amount,currency,outcome)
    VALUES(t,v,p_order,p_event,'refund_conflict',p_payment,p_amount,p_currency,p_outcome)
    ON CONFLICT DO NOTHING;
    RETURN 'conflict';
END $$;
ALTER FUNCTION club.resolve_refund(int,int,uuid,uuid,bigint,text,text,text,uuid,text,uuid,text) OWNER TO club_payments;
CREATE ROLE club_refund_probe NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_refund_probe;
GRANT EXECUTE ON FUNCTION club.reserve_refund(int,int,uuid,uuid,bigint),
    club.resolve_refund(int,int,uuid,uuid,bigint,text,text,text,uuid,text,uuid,text) TO club_refund_probe;

-- An acknowledgement row is immutable and unique per booking/seat. AFTER INSERT also covers ON CONFLICT.
CREATE FUNCTION club.capture_refund() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    ord club.payment_order%ROWTYPE;
    request_key uuid := gen_random_uuid();
BEGIN
    IF TG_TABLE_NAME='refund_ack' THEN
        SELECT * INTO STRICT ord FROM club.payment_order
        WHERE (tenant,venue,kind,entry_id,item_id)=(NEW.tenant,NEW.venue,'booking',NEW.entry_id,NEW.entry_id);
    ELSE
        SELECT * INTO STRICT ord FROM club.payment_order
        WHERE (tenant,venue,kind,entry_id,item_id)=(NEW.tenant,NEW.venue,'seat',NEW.game_id,NEW.seat_id);
    END IF;
    IF (ord.customer,ord.amount,ord.currency,ord.provider) IS DISTINCT FROM
       (NEW.customer,NEW.amount,NEW.currency,NEW.provider)
    THEN RAISE EXCEPTION 'Training refund does not match the purchase'; END IF;
    IF NOT EXISTS (SELECT FROM club.reserve_refund(ord.tenant,ord.venue,ord.id,request_key,NEW.amount)
                   WHERE decision='pending' AND created_now AND NOT disputed_now)
    THEN RAISE EXCEPTION 'Training refund reservation failed'; END IF;
    IF club.resolve_refund(ord.tenant,ord.venue,ord.id,request_key,NEW.amount,NEW.provider,ord.environment,
       ord.merchant,ord.provider_payment,NEW.currency,gen_random_uuid(),'confirmed') IS DISTINCT FROM 'confirmed'
    THEN RAISE EXCEPTION 'Training refund confirmation failed'; END IF;
    RETURN NEW;
END $$;
ALTER FUNCTION club.capture_refund() OWNER TO club_payments;
CREATE TRIGGER capture_booking_refund AFTER INSERT ON club.refund_ack
    FOR EACH ROW EXECUTE FUNCTION club.capture_refund();

-- Use the same evidence in both reports and the worker. One row per order even on repeated callbacks.
-- The owner is subject to forced RLS. Only internal reporting projections may read these columns.
CREATE VIEW club.payment_evidence WITH (security_barrier=true) AS
    SELECT o.tenant,o.venue,o.kind,o.entry_id,o.item_id,o.customer,o.request_id,o.revision,
        o.provider,o.amount,o.returned,
        o.state='declined' AND NOT o.disputed AS no_charge,
        o.state='confirmed' AND NOT o.disputed AND o.held=0 AND ev.order_id IS NOT NULL
        AND NOT EXISTS (SELECT FROM club.payment_issue i
            WHERE (i.tenant,i.venue,i.order_id)=(o.tenant,o.venue,o.id))
        AND (o.returned=0 OR EXISTS (
            SELECT FROM club.refund_part f JOIN club.refund_event r USING (tenant,venue,order_id,request_id)
            WHERE (f.tenant,f.venue,f.order_id)=(o.tenant,o.venue,o.id)
              AND f.state='confirmed' AND f.amount=o.amount
              AND r.provider=o.provider AND r.amount=o.amount AND r.outcome='confirmed')) AS verified
    FROM club.payment_order o
    LEFT JOIN club.payment_event ev
      ON (ev.tenant,ev.venue,ev.order_id)=(o.tenant,o.venue,o.id)
      AND (ev.provider,ev.environment,ev.merchant,ev.provider_payment,ev.amount,ev.currency)=
          (o.provider,o.environment,o.merchant,o.provider_payment,o.amount,o.currency)
      AND ev.outcome='confirmed' AND ev.decision='applied';
ALTER VIEW club.payment_evidence OWNER TO club_payments;

-- Only the refund worker needs to pin the order. Recheck after the lock, in the same transaction.
CREATE FUNCTION club.lock_payment(t int,v int,p_kind text,p_entry uuid,p_item uuid,
    p_customer text,p_request uuid,p_revision int,p_provider text,p_amount bigint)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    locked_order uuid;
BEGIN
    SELECT id INTO locked_order FROM club.payment_order
      WHERE (tenant,venue,kind,entry_id,item_id)=(t,v,p_kind,p_entry,p_item) FOR UPDATE SKIP LOCKED;
    IF NOT FOUND THEN RETURN false; END IF;
    RETURN EXISTS (SELECT FROM club.payment_evidence
      WHERE (tenant,venue,kind,entry_id,item_id)=(t,v,p_kind,p_entry,p_item)
        AND (customer,request_id,revision,provider,amount)=(p_customer,p_request,p_revision,p_provider,p_amount)
        AND verified AND returned=0 AND club.refund_ledger_ok(t,v,locked_order,NULL));
END $$;
ALTER FUNCTION club.lock_payment(int,int,text,uuid,uuid,text,uuid,int,text,bigint) OWNER TO club_payments;
