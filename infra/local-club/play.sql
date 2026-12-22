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
