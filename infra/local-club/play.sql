-- Synthetic domain service only. The booking and report roles have no access to the private roster.
CREATE ROLE club_play LOGIN NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE postgres TO club_play;
GRANT USAGE ON SCHEMA club TO club_play;
GRANT SELECT ON club.access TO club_play;
GRANT EXECUTE ON FUNCTION club.staff_id(),club.actor(),club.scoped(int,int),club.allowed(int,int),club.authorize() TO club_play;

CREATE POLICY manage_games ON club.entry TO club_play
    USING (club.allowed(tenant,venue) AND club.actor()='admin' AND customer='openplay')
    WITH CHECK (club.allowed(tenant,venue) AND club.actor()='admin' AND customer='openplay');
GRANT SELECT, INSERT, UPDATE(status,version) ON club.entry TO club_play;

CREATE TABLE club.game (
    tenant int NOT NULL, venue int NOT NULL, id uuid NOT NULL,
    starts timestamptz NOT NULL, court int NOT NULL CHECK (court BETWEEN 1 AND 3), coach boolean NOT NULL,
    revision int NOT NULL CHECK (revision>0), roster jsonb NOT NULL CHECK (jsonb_typeof(roster)='object'),
    PRIMARY KEY (tenant,venue,id),
    FOREIGN KEY (tenant,venue,id) REFERENCES club.entry(tenant,venue,id)
);
CREATE INDEX game_calendar ON club.game(tenant,venue,starts,id);
ALTER TABLE club.game ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.game FORCE ROW LEVEL SECURITY;
CREATE POLICY games ON club.game TO club_play
    USING (club.allowed(tenant,venue) AND club.actor() IN ('player','guest','admin'))
    WITH CHECK (club.allowed(tenant,venue) AND club.actor() IN ('player','guest','admin'));
GRANT SELECT, INSERT, UPDATE(revision,roster) ON club.game TO club_play;

CREATE TABLE club.play_log (
    staff_id int NOT NULL DEFAULT club.staff_id(),
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL,
    request_id uuid NOT NULL, fingerprint bytea NOT NULL CHECK (octet_length(fingerprint)=32),
    game_id uuid NOT NULL, revision int NOT NULL, action text NOT NULL,
    seat_id uuid, amount bigint,
    provider text CHECK(provider IN ('local','yookassa','tbank')),
    CHECK ((coalesce(amount,0)>0)=(provider IS NOT NULL)),
    UNIQUE(tenant,venue,game_id,seat_id,provider),
    -- Immutable per-command evidence. A cancellation may release several distinct seats.
    released uuid[] NOT NULL DEFAULT '{}',
    CHECK (array_position(released,NULL) IS NULL AND CASE action
        WHEN 'leave' THEN cardinality(released)=1
        WHEN 'cancel' THEN cardinality(released)<=100
        ELSE cardinality(released)=0 END),
    CHECK (CASE WHEN action IN ('join','accept') THEN seat_id IS NOT NULL AND amount IS NOT NULL
        AND amount BETWEEN 0 AND 100000000 ELSE seat_id IS NULL AND amount IS NULL END),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,actor,staff_id,request_id),
    UNIQUE(tenant,venue,game_id,revision),
    UNIQUE(tenant,venue,game_id,seat_id),
    FOREIGN KEY (tenant,venue,game_id) REFERENCES club.game(tenant,venue,id)
);
CREATE TRIGGER capture_seat_payment AFTER INSERT ON club.play_log
    FOR EACH ROW WHEN (NEW.amount>0 OR cardinality(NEW.released)>0) EXECUTE FUNCTION club.capture_payment();
ALTER TABLE club.play_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.play_log FORCE ROW LEVEL SECURITY;
CREATE POLICY game_commands ON club.play_log TO club_play
    USING (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id())
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id());
GRANT SELECT, INSERT ON club.play_log TO club_play;

-- Disposable venue configuration. Every save appends an immutable, scoped revision.
CREATE TABLE club.options (
    staff_id int NOT NULL DEFAULT club.staff_id(),
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL CHECK(actor='owner'),
    revision int NOT NULL CHECK(revision>0), access_version int NOT NULL CHECK(access_version BETWEEN 1 AND revision),
    request_id uuid NOT NULL, email boolean NOT NULL, sms boolean NOT NULL, require_code boolean NOT NULL,
    local_pay boolean NOT NULL, yookassa boolean NOT NULL, tbank boolean NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,revision), UNIQUE(tenant,venue,staff_id,request_id),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor),
    CHECK(email OR sms)
);
INSERT INTO club.options(tenant,venue,actor,revision,access_version,request_id,email,sms,require_code,local_pay,yookassa,tbank)
SELECT tenant,venue,actor,1,1,gen_random_uuid(),true,venue=1,false,tenant=1,false,false
FROM club.access WHERE actor='owner';
ALTER TABLE club.options ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.options FORCE ROW LEVEL SECURITY;
CREATE POLICY read_options ON club.options FOR SELECT TO club_play,club_runtime
    USING (club.allowed(tenant,venue));
CREATE POLICY save_options ON club.options FOR INSERT TO club_runtime
    WITH CHECK (club.allowed(tenant,venue) AND club.actor()='owner');
GRANT SELECT ON club.options TO club_runtime,club_play;
GRANT INSERT ON club.options TO club_runtime;


-- A request is not a successful refund. No external consumer or provider is connected.
CREATE TABLE club.game_refund (
    tenant int NOT NULL, venue int NOT NULL, game_id uuid NOT NULL, seat_id uuid NOT NULL,
    customer text NOT NULL CHECK (customer IN ('player','guest')), amount bigint NOT NULL CHECK(amount>0),
    release_revision int NOT NULL CHECK(release_revision>1),
    requested_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,game_id,seat_id),
    UNIQUE(tenant,venue,game_id,seat_id,customer,amount,release_revision),
    FOREIGN KEY(tenant,venue,game_id) REFERENCES club.game(tenant,venue,id)
);
ALTER TABLE club.game_refund ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.game_refund FORCE ROW LEVEL SECURITY;
CREATE POLICY own_refunds ON club.game_refund TO club_play
    USING (club.allowed(tenant,venue) AND club.actor() IN (customer,'admin'))
    WITH CHECK (club.allowed(tenant,venue) AND club.actor() IN (customer,'admin'));
GRANT SELECT, INSERT ON club.game_refund TO club_play;
CREATE INDEX game_refund_due ON club.game_refund(tenant,venue,requested_at,game_id,seat_id);

-- Only the isolated simulator can acknowledge the exact request. Never overwrite the roster.
CREATE TABLE club.game_refund_ack (
    tenant int NOT NULL, venue int NOT NULL, game_id uuid NOT NULL, seat_id uuid NOT NULL,
    customer text NOT NULL, amount bigint NOT NULL, release_revision int NOT NULL,
    currency text NOT NULL CHECK(currency='RUB'),
    provider text NOT NULL,
    FOREIGN KEY(tenant,venue,game_id,seat_id,provider) REFERENCES club.play_log(tenant,venue,game_id,seat_id,provider),
    confirmed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,venue,game_id,seat_id),
    FOREIGN KEY (tenant,venue,game_id,seat_id,customer,amount,release_revision)
        REFERENCES club.game_refund(tenant,venue,game_id,seat_id,customer,amount,release_revision)
);
CREATE TRIGGER capture_seat_refund AFTER INSERT ON club.game_refund_ack
    FOR EACH ROW EXECUTE FUNCTION club.capture_refund();
ALTER TABLE club.game_refund_ack ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.game_refund_ack FORCE ROW LEVEL SECURITY;
CREATE POLICY own_seat_ack ON club.game_refund_ack FOR SELECT TO club_play
    USING (club.allowed(tenant,venue) AND club.actor() IN (customer,'admin'));
CREATE POLICY report_seat_ack ON club.game_refund_ack FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','finance'));
GRANT SELECT(tenant,venue,game_id,seat_id,customer,amount) ON club.game_refund_ack TO club_play,club_reports;

-- Cross-check the immutable seat purchase, current roster and requested refund in one snapshot.
-- Never return participant IDs or names. A game itself remains a single occupancy, not a second payment.
CREATE POLICY report_game ON club.game FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','finance'));
CREATE POLICY report_log ON club.play_log FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','finance'));
CREATE POLICY report_refund ON club.game_refund FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','finance'));
GRANT SELECT(tenant,venue,id,starts,roster) ON club.game TO club_reports;
GRANT SELECT(tenant,venue,game_id,seat_id,actor,request_id,amount,action,revision,released,provider) ON club.play_log TO club_reports;
GRANT SELECT(tenant,venue,game_id,seat_id,customer,amount,release_revision) ON club.game_refund TO club_reports;

-- Private input for both reports. Only club_reports can execute it.
-- Extract game-wide facts before expanding the roster. A long history of
-- joins and releases must not decompress the full document for each seat.
CREATE FUNCTION club.seat_review_rows(t int, v int, first_slot timestamptz, until_slot timestamptz, after_ref bigint DEFAULT 0, after_seat bigint DEFAULT 0, whole_period boolean DEFAULT false)
RETURNS TABLE(ref bigint, slot timestamptz, amount bigint, state text, payment_state text,
              matched boolean, provider text, seat_no bigint, reason text, entry_key uuid, item_key uuid)
LANGUAGE sql STABLE SECURITY INVOKER SET search_path = pg_catalog, club AS $$
    WITH games AS MATERIALIZED (
        SELECT e.number,g.id,g.starts,g.roster,e.status,
               g.roster->'Terms' AS terms,g.roster->>'Phase' AS phase
        FROM club.game g JOIN club.entry e
          ON (e.tenant,e.venue,e.id)=(g.tenant,g.venue,g.id)
        WHERE club.actor() IN ('owner','finance') AND g.tenant=t AND g.venue=v AND e.customer='openplay'
            AND g.starts>=first_slot AND g.starts<until_slot AND until_slot<=first_slot+interval '168 hours'
            AND (g.starts,e.number) >= (first_slot,after_ref)
    ), evidence AS MATERIALIZED (
        SELECT p.* FROM club.payment_evidence p
        WHERE p.tenant=t AND p.venue=v AND p.kind='seat'
          AND p.entry_id=ANY(ARRAY(SELECT id FROM games))
    ), charges AS (
        SELECT l.game_id,l.seat_id,l.actor,l.amount,l.provider,l.request_id,l.revision FROM club.play_log l JOIN games g ON g.id=l.game_id
        WHERE l.tenant=t AND l.venue=v AND l.seat_id IS NOT NULL
    ), requests AS (
        SELECT f.game_id,f.seat_id,f.customer,f.amount,a.seat_id IS NOT NULL AS settled,
               f.seat_id=ANY(removal.released) AND
                 ((removal.action='leave' AND removal.actor=f.customer)
                  OR (removal.action='cancel' AND removal.actor='admin' AND g.status='cancelled')) AS released
        FROM club.game_refund f JOIN games g ON g.id=f.game_id
        LEFT JOIN club.game_refund_ack a USING(tenant,venue,game_id,seat_id,customer,amount)
        LEFT JOIN club.play_log removal ON (removal.tenant,removal.venue,removal.game_id,removal.revision)
            =(f.tenant,f.venue,f.game_id,f.release_revision)
        WHERE f.tenant=t AND f.venue=v
    ), roster AS (
        SELECT g.id AS game_id,(s.item->>'Id')::uuid AS seat_id,s.item,s.idx
        FROM games g CROSS JOIN LATERAL jsonb_array_elements(g.roster->'Seats') WITH ORDINALITY AS s(item,idx)
    ), history AS (
        SELECT game_id,seat_id,r.item,r.idx,c.actor,c.amount,c.provider,c.request_id,c.revision,f.customer,f.amount AS request_amount,f.settled,f.released,
               row_number() OVER (PARTITION BY game_id ORDER BY r.idx NULLS LAST,seat_id) AS ordinal
        FROM roster r FULL JOIN charges c USING(game_id,seat_id)
        FULL JOIN requests f USING(game_id,seat_id)
    )
    SELECT g.number,g.starts,coalesce(h.amount,0),
        CASE WHEN h.item->>'State'='confirmed' THEN 'confirmed' ELSE 'cancelled' END,
        CASE WHEN h.settled AND h.released AND h.customer=h.actor AND h.request_amount=h.amount
               AND h.item @> jsonb_build_object('State','refund_requested','Actor',h.actor,'Amount',h.amount)
               AND g.terms @> jsonb_build_object('Fee',h.amount) THEN 'refunded'
             WHEN h.request_amount IS NOT NULL THEN 'requested'
             WHEN h.amount>0 THEN 'paid' ELSE 'unpaid' END,
        diagnosis.reason IS NULL, h.provider,
        h.ordinal, diagnosis.reason,g.id,h.seat_id
    FROM games g JOIN history h ON g.id=h.game_id
    LEFT JOIN evidence o ON o.entry_id=g.id AND o.item_id=h.seat_id
    CROSS JOIN LATERAL (
        SELECT CASE
            WHEN h.item IS NULL THEN 'seat_roster'
            WHEN h.amount IS NULL THEN 'seat_log'
            WHEN (h.item @> jsonb_build_object('Amount',h.amount,'Actor',h.actor)
                AND g.terms @> jsonb_build_object('Fee',h.amount)) IS NOT TRUE THEN 'seat_details'
            WHEN ((g.status='cancelled')=(g.phase='cancelled')) IS NOT TRUE THEN 'game_phase'
            WHEN (CASE h.item->>'State'
                WHEN 'confirmed' THEN g.status='confirmed' AND h.request_amount IS NULL
                WHEN 'cancelled' THEN h.amount=0 AND h.request_amount IS NULL
                WHEN 'refund_requested' THEN h.released AND h.amount>0 AND h.request_amount=h.amount AND h.customer=h.actor
                ELSE false END) IS NOT TRUE THEN 'seat_release'
            WHEN h.amount=0 THEN NULL
            WHEN o.entry_id IS NULL THEN 'missing_order'
            WHEN ((o.customer,o.request_id,o.revision,o.provider,o.amount)=
                (h.actor,h.request_id,h.revision,h.provider,h.amount)) IS NOT TRUE THEN 'order_details'
            WHEN o.verified IS NOT TRUE THEN 'payment_evidence'
            WHEN (o.returned=CASE WHEN h.settled THEN h.amount ELSE 0 END) IS NOT TRUE THEN 'refund_balance'
        END AS reason
        OFFSET 0
    ) diagnosis
    WHERE (g.starts,g.number,h.ordinal) > (first_slot,after_ref,after_seat)
    ORDER BY g.starts,g.number,h.ordinal LIMIT CASE WHEN whole_period AND club.actor()='owner' THEN NULL ELSE 501 END
$$;
ALTER FUNCTION club.seat_review_rows(int,int,timestamptz,timestamptz,bigint,bigint,boolean) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.seat_review_rows(int,int,timestamptz,timestamptz,bigint,bigint,boolean) FROM PUBLIC,club_runtime;

CREATE FUNCTION club.seat_reconciliation(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(ref bigint, slot timestamptz, amount bigint, state text, payment_state text,
              matched boolean, provider text, seat_no bigint, reason text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT r.ref,r.slot,r.amount,r.state,r.payment_state,r.matched,r.provider,r.seat_no,r.reason
    FROM club.seat_review_rows(t,v,first_slot,until_slot) r
    WHERE club.actor()='finance' AND club.allowed(t,v)
$$;
ALTER FUNCTION club.seat_reconciliation(int,int,timestamptz,timestamptz) OWNER TO club_reports;
GRANT EXECUTE ON FUNCTION club.seat_reconciliation(int,int,timestamptz,timestamptz) TO club_runtime;

-- Only the owner receives grouped counts. No public reference, price, individual slot or provider leaves this query.
CREATE FUNCTION club.review_totals(t int,v int,first_slot timestamptz,until_slot timestamptz)
RETURNS TABLE(reason text,bookings int,seats int)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH checked AS (
        SELECT b.reason,false AS seat FROM club.booking_review_rows(t,v,first_slot,until_slot) b
        UNION ALL
        SELECT s.reason,true FROM club.seat_review_rows(t,v,first_slot,until_slot) s
        LIMIT 501
    ), totals AS MATERIALIZED (
        -- The NULL key is the count of ALL checked records, including rows that matched.
        SELECT c.reason,count(*) FILTER (WHERE NOT c.seat)::int AS bookings,
               count(*) FILTER (WHERE c.seat)::int AS seats
        FROM checked c
        GROUP BY GROUPING SETS ((c.reason),())
        HAVING GROUPING(c.reason)=1 OR c.reason IS NOT NULL
    )
    SELECT r.reason,r.bookings,r.seats FROM totals r
    WHERE club.actor()='owner' AND club.allowed(t,v)
      AND isfinite(first_slot) AND isfinite(until_slot)
      AND (first_slot AT TIME ZONE 'Asia/Novosibirsk')::time=time '00:00'
      AND until_slot-first_slot IN (interval '24 hours',interval '168 hours')
      AND (r.reason IS NULL OR (SELECT bookings+seats FROM totals WHERE reason IS NULL)<=500)
    ORDER BY r.reason NULLS FIRST
$$;
ALTER FUNCTION club.review_totals(int,int,timestamptz,timestamptz) OWNER TO club_reports;
GRANT EXECUTE ON FUNCTION club.review_totals(int,int,timestamptz,timestamptz) TO club_runtime;

-- A line is for an exact time and resource bundle. A seat invitation never enters this table.
CREATE TABLE club.court_line (
    tenant int NOT NULL, venue int NOT NULL, id uuid NOT NULL,
    starts timestamptz NOT NULL, court int NOT NULL CHECK(court BETWEEN 1 AND 3), coach boolean NOT NULL,
    policy jsonb NOT NULL, waiting jsonb NOT NULL, revision int NOT NULL CHECK(revision>0),
    offer_id uuid, offered_to text, expires timestamptz,
    PRIMARY KEY (tenant,venue,id),
    UNIQUE (tenant,venue,starts,court,coach),
    CHECK (num_nonnulls(offer_id,offered_to,expires)=0 OR
        num_nonnulls(offer_id,offered_to,expires)=3 AND expires <= starts),
    FOREIGN KEY(tenant,venue,offered_to) REFERENCES club.access(tenant,venue,actor)
);
ALTER TABLE club.court_line ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.court_line FORCE ROW LEVEL SECURITY;
CREATE POLICY lines ON club.court_line TO club_play,club_projection
    USING (club.allowed(tenant,venue) AND club.actor() IN ('admin','player','guest'))
    WITH CHECK (club.allowed(tenant,venue) AND club.actor() IN ('admin','player','guest'));
GRANT SELECT,INSERT,UPDATE(waiting,revision,offer_id,offered_to,expires) ON club.court_line TO club_play;
GRANT SELECT,UPDATE(waiting,revision,offer_id,offered_to,expires) ON club.court_line TO club_projection;
CREATE POLICY line_schedule ON club.court_line FOR SELECT TO club_projection
    USING (club.allowed(tenant,venue) AND club.actor()='coach');

CREATE TABLE club.line_log (
    staff_id int NOT NULL DEFAULT club.staff_id(),
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL, request_id uuid NOT NULL,
    fingerprint bytea NOT NULL CHECK(octet_length(fingerprint)=32), line_id uuid NOT NULL,
    PRIMARY KEY(tenant,venue,actor,staff_id,request_id),
    FOREIGN KEY(tenant,venue,line_id) REFERENCES club.court_line(tenant,venue,id)
);
ALTER TABLE club.line_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.line_log FORCE ROW LEVEL SECURITY;
CREATE POLICY line_commands ON club.line_log TO club_play
    USING (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id())
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id());
GRANT SELECT,INSERT ON club.line_log TO club_play;

-- Active reservations, including invitations. Only the issuer needs the unqueued schedule.
CREATE FUNCTION club.occupied(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(slot timestamptz, court_no int, coached boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT starts,court,coach FROM club.entry
    WHERE tenant=t AND venue=v AND starts >= first_slot AND starts < until_slot AND status <> 'cancelled'
    UNION ALL
    SELECT starts,court,coach FROM club.court_line
    WHERE tenant=t AND venue=v AND starts >= first_slot AND starts < until_slot AND expires > statement_timestamp()
$$;
ALTER FUNCTION club.occupied(int,int,timestamptz,timestamptz) OWNER TO club_projection;
GRANT EXECUTE ON FUNCTION club.occupied(int,int,timestamptz,timestamptz) TO club_play;

-- Only project the signed-in test player's own resource claims, never someone else's booking details.
GRANT SELECT(customer) ON club.entry TO club_projection;
CREATE FUNCTION club.mine(first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(slot timestamptz, court_no int, coached boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT starts,court,coach FROM club.entry
    WHERE customer=club.actor() AND club.actor() IN ('player','guest')
      AND starts >= first_slot AND starts < until_slot AND status='confirmed'
$$;
ALTER FUNCTION club.mine(timestamptz,timestamptz) OWNER TO club_projection;
GRANT EXECUTE ON FUNCTION club.mine(timestamptz,timestamptz) TO club_play;

-- A direct booking cannot jump FIFO in the gap between a cancellation and the first refresh.
-- Do not block a free court on behalf of a bundle whose coach is still busy.
CREATE FUNCTION club.held(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(slot timestamptz, court_no int, coached boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT l.starts,l.court,l.coach FROM club.court_line l
    WHERE l.tenant=t AND l.venue=v AND l.starts >= first_slot AND l.starts < until_slot
      AND (l.expires > statement_timestamp() OR
        (l.starts > statement_timestamp() AND l.policy->>'Order'='fifo'
          AND jsonb_array_length(l.waiting->'Waiting')>0
          AND NOT EXISTS (SELECT FROM club.occupied(t,v,l.starts,l.starts+interval '1 hour') o
              WHERE o.court_no=l.court OR o.coached AND l.coach)))
$$;
ALTER FUNCTION club.held(int,int,timestamptz,timestamptz) OWNER TO club_projection;

CREATE OR REPLACE FUNCTION club.busy(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(slot timestamptz, court_no int, coached boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT starts,court,coach FROM club.entry
    WHERE tenant=t AND venue=v AND starts >= first_slot AND starts < until_slot AND status <> 'cancelled'
    UNION ALL SELECT * FROM club.held(t,v,first_slot,until_slot)
$$;

-- The caller holds the same transaction-scoped court/coach locks as the issuer.
-- Consumption rolls back with a failed booking. No queue data crosses this boundary.
CREATE FUNCTION club.claim_offer(at_time timestamptz, court_no int, coaching boolean, invitation uuid)
RETURNS boolean LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE instant timestamptz := clock_timestamp();
BEGIN
    IF invitation IS NULL THEN
        RETURN NOT EXISTS (SELECT FROM club.held(current_setting('club.tenant')::int,
            current_setting('club.venue')::int,at_time,at_time+interval '1 hour') h
            WHERE h.court_no=claim_offer.court_no OR h.coached AND coaching);
    END IF;
    UPDATE club.court_line
       SET waiting=jsonb_set(waiting,'{Offer}','null'::jsonb), revision=revision+1,
           offer_id=NULL,offered_to=NULL,expires=NULL
     WHERE starts=at_time AND court=court_no AND coach=coaching AND expires>instant
       AND offered_to=club.actor() AND offer_id=invitation;
    RETURN FOUND;
END $$;
ALTER FUNCTION club.claim_offer(timestamptz,int,boolean,uuid) OWNER TO club_projection;
GRANT EXECUTE ON FUNCTION club.claim_offer(timestamptz,int,boolean,uuid) TO club_runtime,club_play;
