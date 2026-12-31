-- Only in a new private initdb cluster. This is not a migration or a grant for InternalStand.
CREATE EXTENSION btree_gist;
REVOKE ALL ON DATABASE postgres FROM PUBLIC;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
CREATE ROLE club_runtime LOGIN NOSUPERUSER NOBYPASSRLS;
CREATE ROLE club_projection NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE postgres TO club_runtime;
CREATE SCHEMA club;
REVOKE ALL ON SCHEMA club FROM PUBLIC;
GRANT USAGE ON SCHEMA club TO club_runtime, club_projection;
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

-- These grants model synthetic sessions. Only the API chooses a profile.
CREATE TABLE club.access (
    tenant int NOT NULL,
    venue int NOT NULL,
    actor text NOT NULL CHECK (actor IN ('player','guest','admin','coach','owner','finance','visitor','openplay')),
    enabled boolean NOT NULL DEFAULT true,
    archived boolean NOT NULL DEFAULT false,
    card_version int NOT NULL DEFAULT 1 CHECK(card_version>0),
    PRIMARY KEY (tenant,venue,actor)
);
INSERT INTO club.access(tenant,venue,actor)
SELECT t,v,a FROM (VALUES (1,1),(1,2),(2,1)) AS sites(t,v)
CROSS JOIN unnest(ARRAY['player','guest','admin','coach','owner','finance','visitor']) AS a;
-- Resource holder only. There is no corresponding login or selectable user.
INSERT INTO club.access(tenant,venue,actor,enabled) VALUES (1,1,'openplay',false);

CREATE FUNCTION club.staff_id() RETURNS int LANGUAGE sql STABLE AS $$
    SELECT coalesce(nullif(current_setting('club.staff_id',true),'')::int,0)
$$;
CREATE FUNCTION club.actor() RETURNS text LANGUAGE sql STABLE AS $$
    SELECT nullif(current_setting('club.actor', true), '')
$$;
CREATE FUNCTION club.scoped(t int, v int) RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT t::text = current_setting('club.tenant', true)
       AND v::text = current_setting('club.venue', true)
$$;
ALTER TABLE club.access ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.access FORCE ROW LEVEL SECURITY;
CREATE POLICY own_grant ON club.access FOR SELECT
    USING (club.scoped(tenant,venue) AND actor = club.actor());
GRANT SELECT ON club.access TO club_runtime, club_projection;

-- Archive and independent grant revocation both conflict with admission. The lock lasts through receipt lookup and commit.
CREATE FUNCTION club.authorize() RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER
SET search_path = pg_catalog, club AS $$
    SELECT enabled FROM club.access
    WHERE club.scoped(tenant,venue) AND actor = club.actor() AND enabled AND NOT archived FOR SHARE
$$;
CREATE FUNCTION club.allowed(t int, v int) RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT club.scoped(t,v) AND EXISTS (
        SELECT FROM club.access WHERE tenant=t AND venue=v AND actor=club.actor() AND enabled AND NOT archived)
$$;

-- Exactly one court and zero or one coach. Both claims are inseparable.
CREATE TABLE club.entry (
    tenant int NOT NULL, venue int NOT NULL, id uuid NOT NULL,
    number bigint GENERATED ALWAYS AS IDENTITY,
    customer text NOT NULL,
    court int NOT NULL CHECK (court BETWEEN 1 AND 3),
    coach boolean NOT NULL,
    coach_id int CHECK(coach_id IS NULL OR coach AND coach_id>0),
    starts timestamptz NOT NULL,
    ends timestamptz NOT NULL CHECK (ends = starts + interval '1 hour'),
    CHECK (isfinite(starts) AND
        date_trunc('hour',starts AT TIME ZONE 'Asia/Novosibirsk') = starts AT TIME ZONE 'Asia/Novosibirsk' AND
        extract(hour FROM starts AT TIME ZONE 'Asia/Novosibirsk') BETWEEN 9 AND 20),
    price bigint NOT NULL CHECK (price >= 0),
    currency text NOT NULL DEFAULT 'RUB' CHECK (currency = 'RUB'),
    status text NOT NULL CHECK (status IN ('confirmed','cancelled','maintenance','attended')),
    provider text CHECK(provider IN ('local','yookassa','tbank')),
    CHECK ((payment='unpaid')=(provider IS NULL)),
    UNIQUE (tenant,venue,id,provider),
    payment text NOT NULL CHECK (payment IN ('unpaid','paid','requested','review')),
    version int NOT NULL CHECK (version > 0),
    PRIMARY KEY(tenant,venue,id),
    FOREIGN KEY(tenant,venue,customer) REFERENCES club.access(tenant,venue,actor),
    CHECK (customer IN ('player','guest') AND status <> 'maintenance' OR
        customer = 'admin' AND NOT coach AND status IN ('maintenance','cancelled') AND price=0 AND payment='unpaid' OR
        customer = 'openplay' AND status IN ('confirmed','cancelled') AND price=0 AND payment='unpaid'),
    EXCLUDE USING gist (tenant WITH =,venue WITH =,court WITH =,tstzrange(starts,ends,'[)') WITH &&)
        WHERE (status <> 'cancelled'),
    EXCLUDE USING gist (tenant WITH =,venue WITH =,(coalesce(coach_id,0)) WITH =,tstzrange(starts,ends,'[)') WITH &&)
        WHERE (coach AND status <> 'cancelled')
);
CREATE INDEX entry_calendar ON club.entry(tenant,venue,starts,id);
-- The original number never changes. A move can change both starts and court.
CREATE INDEX entry_receipt_number ON club.entry(tenant,venue,number);
CREATE INDEX entry_revised ON club.entry(tenant,venue) WHERE version>1;
ALTER TABLE club.entry ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.entry FORCE ROW LEVEL SECURITY;
CREATE POLICY profiles ON club.entry TO club_runtime
    USING (club.allowed(tenant,venue) AND (club.actor() IN (customer,'admin') OR (club.actor()='coach' AND coach AND coalesce(coach_id,0)=club.staff_id())))
    WITH CHECK (club.allowed(tenant,venue) AND club.actor() IN (customer,'admin') AND customer<>'openplay');
GRANT SELECT, INSERT ON club.entry TO club_runtime;
GRANT UPDATE(court,coach,coach_id,starts,ends,price,status,payment,version,provider) ON club.entry TO club_runtime;

-- A non-owner can project only occupancy in the current venue, never names, prices or ids.
CREATE POLICY slots ON club.entry FOR SELECT TO club_projection
    USING (club.allowed(tenant,venue) AND club.actor() IN ('player','guest','admin','coach'));
GRANT SELECT(tenant,venue,starts,court,coach,status) ON club.entry TO club_projection;
CREATE FUNCTION club.busy(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(slot timestamptz, court_no int, coached boolean)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT starts,court,coach FROM club.entry
    WHERE tenant=t AND venue=v AND starts >= first_slot AND starts < until_slot AND status <> 'cancelled'
$$;
ALTER FUNCTION club.busy(int,int,timestamptz,timestamptz) OWNER TO club_projection;
GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA club TO club_runtime;
GRANT EXECUTE ON FUNCTION club.scoped(int,int), club.allowed(int,int), club.actor() TO club_projection;

-- Append-only snapshots serve as the command receipt and transition journal in this fixture.
CREATE TABLE club.receipt (
    staff_id int NOT NULL DEFAULT club.staff_id(),
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL, request_id uuid NOT NULL,
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint)=32),
    action text NOT NULL, entry_id uuid NOT NULL, version int NOT NULL,
    snapshot jsonb NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,actor,staff_id,request_id),
    UNIQUE(tenant,venue,entry_id,version),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor),
    FOREIGN KEY(tenant,venue,entry_id) REFERENCES club.entry(tenant,venue,id)
);
ALTER TABLE club.receipt ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.receipt FORCE ROW LEVEL SECURITY;
CREATE POLICY personal ON club.receipt TO club_runtime
    USING (club.allowed(tenant,venue) AND actor=club.actor() AND actor IN ('player','guest','admin')
        AND staff_id=club.staff_id())
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND actor IN ('player','guest','admin')
        AND staff_id=club.staff_id());
GRANT SELECT, INSERT ON club.receipt TO club_runtime;

-- A cancel receipt requests a refund. Only the independent local simulator can acknowledge it.
CREATE TABLE club.refund_ack (
    tenant int NOT NULL, venue int NOT NULL, entry_id uuid NOT NULL, version int NOT NULL,
    customer text NOT NULL CHECK(customer IN ('player','guest')),
    amount bigint NOT NULL CHECK(amount>0), currency text NOT NULL CHECK(currency='RUB'),
    confirmed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    provider text NOT NULL,
    FOREIGN KEY (tenant,venue,entry_id,provider) REFERENCES club.entry(tenant,venue,id,provider),
    PRIMARY KEY (tenant,venue,entry_id),
    FOREIGN KEY (tenant,venue,entry_id,version) REFERENCES club.receipt(tenant,venue,entry_id,version)
);
ALTER TABLE club.refund_ack ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.refund_ack FORCE ROW LEVEL SECURITY;
CREATE POLICY own_confirmation ON club.refund_ack FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor() IN (customer,'admin'));
GRANT SELECT ON club.refund_ack TO club_runtime;
CREATE INDEX pending_refunds ON club.entry(tenant,venue,id) WHERE payment='requested';
