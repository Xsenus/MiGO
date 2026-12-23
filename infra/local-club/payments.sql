-- Private LocalClub only. Merchant names and transaction ids are generated here, never by the browser.
CREATE ROLE club_payments NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_payments;
GRANT EXECUTE ON FUNCTION club.scoped(int,int) TO club_payments;

CREATE TABLE club.payment_order (
    tenant int NOT NULL, venue int NOT NULL, id uuid NOT NULL DEFAULT gen_random_uuid(),
    kind text NOT NULL CHECK(kind IN ('booking','seat')), entry_id uuid NOT NULL, item_id uuid NOT NULL,
    customer text NOT NULL CHECK(customer IN ('player','guest')), request_id uuid NOT NULL,
    revision int NOT NULL CHECK(revision>0), amount bigint NOT NULL CHECK(amount>0),
    currency text NOT NULL DEFAULT 'RUB' CHECK(currency='RUB'),
    provider text NOT NULL CHECK(provider IN ('local','yookassa','tbank')),
    environment text NOT NULL DEFAULT 'training' CHECK(environment='training'),
    merchant text GENERATED ALWAYS AS ('club-'||tenant::text||'-'||venue::text) STORED,
    provider_payment uuid NOT NULL DEFAULT gen_random_uuid(),
    state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','unknown','confirmed','declined')),
    closed boolean NOT NULL DEFAULT false, disputed boolean NOT NULL DEFAULT false,
    created timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,venue,id),
    UNIQUE (tenant,venue,kind,entry_id,item_id),
    UNIQUE (tenant,venue,kind,customer,request_id),
    UNIQUE (provider,environment,merchant,provider_payment),
    CHECK(kind<>'booking' OR item_id=entry_id),
    FOREIGN KEY(tenant,venue,customer) REFERENCES club.access(tenant,venue,actor),
    FOREIGN KEY(tenant,venue,entry_id) REFERENCES club.entry(tenant,venue,id)
);

-- Append-only evidence. An event key is not the browser command key.
CREATE TABLE club.payment_event (
    tenant int NOT NULL, venue int NOT NULL, order_id uuid NOT NULL,
    provider text NOT NULL, environment text NOT NULL, merchant text NOT NULL,
    event_id uuid NOT NULL, provider_payment uuid NOT NULL,
    amount bigint NOT NULL, currency text NOT NULL,
    outcome text NOT NULL CHECK(outcome IN ('unknown','confirmed','declined')),
    decision text NOT NULL CHECK(decision IN ('applied','ignored','mismatch','conflict','late')),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(provider,environment,merchant,event_id),
    FOREIGN KEY(tenant,venue,order_id) REFERENCES club.payment_order(tenant,venue,id)
);
CREATE INDEX payment_event_order ON club.payment_event(tenant,venue,order_id);
CREATE UNIQUE INDEX one_confirmed_payment ON club.payment_event(tenant,venue,order_id)
    WHERE outcome='confirmed' AND decision='applied';

-- Keep the first discrepant payload per reason. Retries must not overwrite the original event.
CREATE TABLE club.payment_issue (
    tenant int NOT NULL, venue int NOT NULL, order_id uuid NOT NULL, event_id uuid NOT NULL,
    reason text NOT NULL CHECK(reason IN ('reused','mismatch','conflict','late','refund_conflict')),
    provider_payment uuid NOT NULL, amount bigint NOT NULL, currency text NOT NULL, outcome text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,order_id,event_id,reason),
    FOREIGN KEY(tenant,venue,order_id) REFERENCES club.payment_order(tenant,venue,id)
);

ALTER TABLE club.payment_order ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.payment_order FORCE ROW LEVEL SECURITY;
ALTER TABLE club.payment_event ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.payment_event FORCE ROW LEVEL SECURITY;
ALTER TABLE club.payment_issue ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.payment_issue FORCE ROW LEVEL SECURITY;
CREATE POLICY scoped_orders ON club.payment_order TO club_payments
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
CREATE POLICY scoped_events ON club.payment_event TO club_payments
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
CREATE POLICY scoped_issues ON club.payment_issue TO club_payments
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
GRANT SELECT, INSERT, UPDATE(state,closed,disputed) ON club.payment_order TO club_payments;
GRANT SELECT, INSERT ON club.payment_event,club.payment_issue TO club_payments;

-- Only the isolated simulator can submit a normalized event. No browser/webhook route.
CREATE FUNCTION club.record_payment(t int,v int,p_provider text,p_env text,p_merchant text,
    p_order uuid,p_payment uuid,p_event uuid,p_amount bigint,p_currency text,p_outcome text)
RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    ord club.payment_order%ROWTYPE;
    seen club.payment_event%ROWTYPE;
    decision_code text;
BEGIN
    IF club.scoped(t,v) IS NOT TRUE OR p_event IS NULL OR p_payment IS NULL OR
       p_event='00000000-0000-0000-0000-000000000000' OR p_amount IS NULL OR p_amount<=0 OR
       p_currency IS NULL OR p_currency !~ '^[A-Z]{3}$' OR p_outcome IS NULL OR
       p_outcome NOT IN ('unknown','confirmed','declined') OR p_env IS DISTINCT FROM 'training'
       OR p_merchant IS DISTINCT FROM ('club-'||t::text||'-'||v::text)
       OR p_provider IS NULL OR p_provider NOT IN ('local','yookassa','tbank')
    THEN RETURN 'denied'; END IF;

    -- Serialize concurrent deliveries for a merchant, including reuse of an id for a second order.
    PERFORM pg_advisory_xact_lock(hashtextextended('club:event:'||p_provider||':'||p_merchant||':'||p_event::text,0));
    SELECT * INTO ord FROM club.payment_order
    WHERE (tenant,venue,id,provider,environment,merchant)=(t,v,p_order,p_provider,p_env,p_merchant)
    FOR UPDATE;
    IF NOT FOUND THEN RETURN 'denied'; END IF;
    SELECT * INTO seen FROM club.payment_event
    WHERE (tenant,venue,provider,environment,merchant,event_id)=(t,v,p_provider,p_env,p_merchant,p_event);
    IF FOUND THEN
        IF (seen.order_id,seen.provider_payment,seen.amount,seen.currency,seen.outcome)
            =(p_order,p_payment,p_amount,p_currency,p_outcome) THEN RETURN 'duplicate'; END IF;
        decision_code := 'reused';
    ELSE
        decision_code := CASE
            WHEN (ord.provider_payment,ord.amount,ord.currency)<>(p_payment,p_amount,p_currency) THEN 'mismatch'
            WHEN ord.state=p_outcome THEN 'ignored'
            WHEN ord.state IN ('confirmed','declined') AND p_outcome='unknown' THEN 'ignored'
            WHEN ord.state IN ('confirmed','declined') THEN 'conflict'
            WHEN ord.closed AND p_outcome='confirmed' THEN 'late'
            ELSE 'applied' END;
        INSERT INTO club.payment_event(tenant,venue,order_id,provider,environment,merchant,
            event_id,provider_payment,amount,currency,outcome,decision)
        VALUES(t,v,p_order,p_provider,p_env,p_merchant,p_event,p_payment,p_amount,p_currency,p_outcome,decision_code);
    END IF;
    IF decision_code='applied' THEN
        UPDATE club.payment_order SET state=p_outcome WHERE (tenant,venue,id)=(t,v,p_order);
    ELSIF decision_code<>'ignored' THEN
        INSERT INTO club.payment_issue(tenant,venue,order_id,event_id,reason,provider_payment,amount,currency,outcome)
        VALUES(t,v,p_order,p_event,decision_code,p_payment,p_amount,p_currency,p_outcome)
        ON CONFLICT DO NOTHING;
        -- A late confirmation is real evidence even though it cannot grant the resource.
        UPDATE club.payment_order SET disputed=true,
            state=CASE WHEN decision_code='late' THEN 'confirmed' ELSE state END
        WHERE (tenant,venue,id)=(t,v,p_order) AND (NOT disputed OR decision_code='late');
    END IF;
    RETURN decision_code;
END $$;
ALTER FUNCTION club.record_payment(int,int,text,text,text,uuid,uuid,uuid,bigint,text,text) OWNER TO club_payments;

-- A non-login role for the isolated input probe. Browser and background logins cannot assume it.
CREATE ROLE club_payment_input NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_payment_input;
GRANT EXECUTE ON FUNCTION club.record_payment(int,int,text,text,text,uuid,uuid,uuid,bigint,text,text) TO club_payment_input;

-- Check the exact command and its confirmation. The refund worker also pins the order until commit.
CREATE FUNCTION club.payment_verified(t int,v int,p_kind text,p_entry uuid,p_item uuid,
    p_customer text,p_request uuid,p_revision int,p_provider text,p_amount bigint,p_lock boolean,p_refunded boolean)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    ord club.payment_order%ROWTYPE;
BEGIN
    IF p_lock THEN
        PERFORM FROM club.payment_order
          WHERE (tenant,venue,kind,entry_id,item_id)=(t,v,p_kind,p_entry,p_item) FOR UPDATE SKIP LOCKED;
        IF NOT FOUND THEN RETURN false; END IF;
    END IF;
    SELECT * INTO ord FROM club.payment_order
      WHERE (tenant,venue,kind,entry_id,item_id)=(t,v,p_kind,p_entry,p_item)
        AND (customer,request_id,revision,provider,amount)=(p_customer,p_request,p_revision,p_provider,p_amount)
        AND state='confirmed' AND NOT disputed AND held=0
        AND returned=CASE WHEN p_refunded THEN p_amount ELSE 0 END;
    IF NOT FOUND THEN RETURN false; END IF;
    IF p_refunded AND NOT EXISTS (
        SELECT FROM club.refund_part f WHERE (f.tenant,f.venue,f.order_id)=(t,v,ord.id)
          AND f.state='confirmed' AND f.amount=p_amount
          AND EXISTS (SELECT FROM club.refund_event r WHERE
            (r.tenant,r.venue,r.order_id,r.request_id,r.provider,r.amount)=(t,v,ord.id,f.request_id,p_provider,p_amount)
            AND r.outcome='confirmed'))
    THEN RETURN false; END IF;
    RETURN EXISTS (SELECT FROM club.payment_event WHERE (tenant,venue,order_id)=(t,v,ord.id)
      AND (provider,environment,merchant,provider_payment,amount,currency)=
          (ord.provider,ord.environment,ord.merchant,ord.provider_payment,ord.amount,ord.currency)
      AND outcome='confirmed' AND decision='applied')
      AND NOT EXISTS (SELECT FROM club.payment_issue WHERE (tenant,venue,order_id)=(t,v,ord.id));
END $$;
ALTER FUNCTION club.payment_verified(int,int,text,uuid,uuid,text,uuid,int,text,bigint,boolean,boolean) OWNER TO club_payments;

CREATE FUNCTION club.no_charge(t int,v int,p_entry uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT club.scoped(t,v) IS TRUE AND NOT EXISTS (
        SELECT FROM club.payment_order WHERE (tenant,venue,kind,entry_id,item_id)=(t,v,'booking',p_entry,p_entry)
          AND (state<>'declined' OR disputed))
$$;
ALTER FUNCTION club.no_charge(int,int,uuid) OWNER TO club_payments;

-- An ordinary pay or paid seat purchase and its synchronous training confirmation commit together.
-- For an asynchronous provider the verified adapter, not this trigger, must supply the confirmation.
CREATE FUNCTION club.capture_payment() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    ord club.payment_order%ROWTYPE;
BEGIN
    IF TG_TABLE_NAME='receipt' THEN
        IF NEW.action='cancel' THEN
            UPDATE club.payment_order SET closed=true
              WHERE (tenant,venue,kind,entry_id,item_id)=(NEW.tenant,NEW.venue,'booking',NEW.entry_id,NEW.entry_id)
              RETURNING * INTO ord;
            -- Opposite order: a provider confirmation arrived before cancellation of an unpaid booking.
            -- An ordinary settled payment goes through the existing refund policy instead.
            IF FOUND AND ord.state='confirmed' AND NEW.snapshot->>'payment'='unpaid' THEN
                UPDATE club.payment_order SET disputed=true WHERE (tenant,venue,id)=(ord.tenant,ord.venue,ord.id);
                INSERT INTO club.payment_issue(tenant,venue,order_id,event_id,reason,provider_payment,amount,currency,outcome)
                SELECT tenant,venue,order_id,event_id,'late',provider_payment,amount,currency,outcome
                FROM club.payment_event WHERE (tenant,venue,order_id)=(ord.tenant,ord.venue,ord.id)
                    AND decision='applied' AND outcome='confirmed' ON CONFLICT DO NOTHING;
            END IF;
            RETURN NEW;
        END IF;
        IF NEW.action<>'pay' THEN RETURN NEW; END IF;
        IF NOT (NEW.snapshot @> jsonb_build_object('id',NEW.entry_id,'tenant',NEW.tenant,'venue',NEW.venue,
                'customer',NEW.actor,'version',NEW.version,'currency','RUB','status','confirmed','payment','paid'))
        THEN RAISE EXCEPTION 'Invalid training payment snapshot'; END IF;
        INSERT INTO club.payment_order(tenant,venue,kind,entry_id,item_id,customer,request_id,revision,amount,provider)
        VALUES(NEW.tenant,NEW.venue,'booking',NEW.entry_id,NEW.entry_id,NEW.actor,NEW.request_id,
               NEW.version,(NEW.snapshot->>'price')::bigint,NEW.snapshot->>'provider')
        RETURNING * INTO ord;
    ELSE
        IF cardinality(NEW.released)>0 THEN
            UPDATE club.payment_order SET closed=true
              WHERE (tenant,venue,kind,entry_id)=(NEW.tenant,NEW.venue,'seat',NEW.game_id)
                AND item_id=ANY(NEW.released);
        END IF;
        IF NEW.amount IS NULL OR NEW.amount=0 THEN RETURN NEW; END IF;
        INSERT INTO club.payment_order(tenant,venue,kind,entry_id,item_id,customer,request_id,revision,amount,provider)
        VALUES(NEW.tenant,NEW.venue,'seat',NEW.game_id,NEW.seat_id,NEW.actor,NEW.request_id,
               NEW.revision,NEW.amount,NEW.provider)
        RETURNING * INTO ord;
    END IF;
    IF club.record_payment(ord.tenant,ord.venue,ord.provider,ord.environment,ord.merchant,
            ord.id,ord.provider_payment,gen_random_uuid(),ord.amount,ord.currency,'confirmed')
       IS DISTINCT FROM 'applied' THEN RAISE EXCEPTION 'Training payment not confirmed'; END IF;
    RETURN NEW;
END $$;
ALTER FUNCTION club.capture_payment() OWNER TO club_payments;
CREATE TRIGGER capture_payment AFTER INSERT ON club.receipt
    FOR EACH ROW WHEN (NEW.action IN ('pay','cancel')) EXECUTE FUNCTION club.capture_payment();
