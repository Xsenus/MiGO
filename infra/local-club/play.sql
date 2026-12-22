-- Synthetic domain service only. The booking and report roles have no access to the private roster.
CREATE ROLE club_play LOGIN NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE postgres TO club_play;
GRANT USAGE ON SCHEMA club TO club_play;
GRANT SELECT ON club.access TO club_play;
GRANT EXECUTE ON FUNCTION club.actor(),club.scoped(int,int),club.allowed(int,int),club.authorize() TO club_play;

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
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL,
    request_id uuid NOT NULL, fingerprint bytea NOT NULL CHECK (octet_length(fingerprint)=32),
    game_id uuid NOT NULL, revision int NOT NULL, action text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,actor,request_id),
    UNIQUE(tenant,venue,game_id,revision),
    FOREIGN KEY (tenant,venue,game_id) REFERENCES club.game(tenant,venue,id)
);
ALTER TABLE club.play_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.play_log FORCE ROW LEVEL SECURITY;
CREATE POLICY game_commands ON club.play_log TO club_play
    USING (club.allowed(tenant,venue) AND actor=club.actor())
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor());
GRANT SELECT, INSERT ON club.play_log TO club_play;

-- A request is not a successful refund. No external consumer or provider is connected.
CREATE TABLE club.game_refund (
    tenant int NOT NULL, venue int NOT NULL, game_id uuid NOT NULL, seat_id uuid NOT NULL,
    customer text NOT NULL CHECK (customer IN ('player','guest')), amount bigint NOT NULL CHECK(amount>0),
    requested_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,game_id,seat_id),
    FOREIGN KEY(tenant,venue,game_id) REFERENCES club.game(tenant,venue,id)
);
ALTER TABLE club.game_refund ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.game_refund FORCE ROW LEVEL SECURITY;
CREATE POLICY own_refunds ON club.game_refund TO club_play
    USING (club.allowed(tenant,venue) AND club.actor() IN (customer,'admin'))
    WITH CHECK (club.allowed(tenant,venue) AND club.actor() IN (customer,'admin'));
GRANT SELECT, INSERT ON club.game_refund TO club_play;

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
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL, request_id uuid NOT NULL,
    fingerprint bytea NOT NULL CHECK(octet_length(fingerprint)=32), line_id uuid NOT NULL,
    PRIMARY KEY(tenant,venue,actor,request_id),
    FOREIGN KEY(tenant,venue,line_id) REFERENCES club.court_line(tenant,venue,id)
);
ALTER TABLE club.line_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.line_log FORCE ROW LEVEL SECURITY;
CREATE POLICY line_commands ON club.line_log TO club_play
    USING (club.allowed(tenant,venue) AND actor=club.actor())
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor());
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
