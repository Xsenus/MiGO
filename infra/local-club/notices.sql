-- Loopback fixture only. Trigger writer, background worker and readers use different roles.
CREATE ROLE club_publish NOLOGIN NOSUPERUSER NOBYPASSRLS;
CREATE ROLE club_dispatch LOGIN NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE postgres TO club_dispatch;
GRANT USAGE ON SCHEMA club TO club_dispatch,club_publish;
GRANT EXECUTE ON FUNCTION club.scoped(int,int) TO club_dispatch,club_publish;
GRANT EXECUTE ON FUNCTION club.allowed(int,int),club.actor() TO club_publish;
GRANT SELECT ON club.access TO club_publish;

CREATE TABLE club.outbox (
    tenant int NOT NULL, venue int NOT NULL, id uuid NOT NULL DEFAULT gen_random_uuid(),
    recipient text NOT NULL CHECK(recipient IN ('admin','player','guest')),
    kind text NOT NULL CHECK(kind IN ('book','move','cancel','pay','court_offer','seat_offer',
        'decision','hold','game_cancelled','refund_requested')),
    starts timestamptz NOT NULL, court int NOT NULL CHECK(court BETWEEN 1 AND 3),
    created timestamptz NOT NULL DEFAULT clock_timestamp(), expires timestamptz,
    state text NOT NULL DEFAULT 'ready' CHECK(state IN ('ready','leased','done','dead')),
    available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    lease uuid, attempts int NOT NULL DEFAULT 0 CHECK(attempts BETWEEN 0 AND 4),
    CHECK ((state='leased')=(lease IS NOT NULL)),
    PRIMARY KEY (tenant,venue,id),
    FOREIGN KEY(tenant,venue,recipient) REFERENCES club.access(tenant,venue,actor)
);
CREATE INDEX outbox_due ON club.outbox(tenant,venue,available_at,id) WHERE state IN ('ready','leased');
ALTER TABLE club.outbox ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.outbox FORCE ROW LEVEL SECURITY;
CREATE POLICY emit ON club.outbox FOR INSERT TO club_publish WITH CHECK (club.allowed(tenant,venue));
CREATE POLICY process ON club.outbox TO club_dispatch
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
GRANT INSERT ON club.outbox TO club_publish;
GRANT SELECT,UPDATE(state,available_at,lease,attempts) ON club.outbox TO club_dispatch;

CREATE TABLE club.inbox (
    tenant int NOT NULL, venue int NOT NULL, id uuid NOT NULL, recipient text NOT NULL,
    kind text NOT NULL, starts timestamptz NOT NULL, court int NOT NULL, created timestamptz NOT NULL,
    expires timestamptz, PRIMARY KEY (tenant,venue,id),
    FOREIGN KEY (tenant,venue,id) REFERENCES club.outbox(tenant,venue,id)
);
CREATE INDEX inbox_recent ON club.inbox(tenant,venue,recipient,created DESC,id);
ALTER TABLE club.inbox ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.inbox FORCE ROW LEVEL SECURITY;
CREATE POLICY inbox_add ON club.inbox FOR INSERT TO club_dispatch WITH CHECK (club.scoped(tenant,venue));
CREATE POLICY inbox_read ON club.inbox FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND recipient=club.actor());
GRANT INSERT ON club.inbox TO club_dispatch;
GRANT SELECT ON club.inbox TO club_runtime;

-- Only fixed event kinds and the public slot. No contact details, amounts, invite tokens or caller-supplied body.
CREATE FUNCTION club.enqueue_notice() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    party text;
    invite jsonb;
    phase text;
    item jsonb;
BEGIN
    IF TG_TABLE_NAME='receipt' THEN
        party := NEW.snapshot->>'customer';
        IF party IN ('player','guest') AND NEW.action IN ('book','cancel','move','pay') THEN
            INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court)
            VALUES(NEW.tenant,NEW.venue,party,NEW.action,(NEW.snapshot->>'starts')::timestamptz,
                (NEW.snapshot->>'court')::int);
        END IF;
    ELSIF TG_TABLE_NAME='court_line' THEN
        IF NEW.offer_id IS NOT NULL AND NEW.offer_id IS DISTINCT FROM OLD.offer_id THEN
            INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court,expires)
            VALUES(NEW.tenant,NEW.venue,NEW.offered_to,'court_offer',NEW.starts,NEW.court,NEW.expires);
        END IF;
    ELSIF TG_TABLE_NAME='game' THEN
        invite := NEW.roster->'Queue'->'Offer';
        IF invite->>'Id' IS NOT NULL AND invite IS DISTINCT FROM OLD.roster->'Queue'->'Offer' THEN
            INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court,expires)
            VALUES(NEW.tenant,NEW.venue,invite->>'Actor','seat_offer',NEW.starts,NEW.court,
                (invite->>'Until')::timestamptz);
        END IF;
        phase := NEW.roster->>'Phase';
        IF phase='decision' AND OLD.roster->>'Phase'<>'decision' THEN
            INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court)
            VALUES(NEW.tenant,NEW.venue,'admin','decision',NEW.starts,NEW.court);
        END IF;
        IF phase IN ('cancelled','running') AND NEW.roster->>'DecidedAt' IS NOT NULL
          AND OLD.roster->>'DecidedAt' IS NULL THEN
            INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court)
            SELECT NEW.tenant,NEW.venue,s->>'Actor',
                CASE WHEN phase='cancelled' THEN 'game_cancelled' ELSE 'hold' END,NEW.starts,NEW.court
            FROM jsonb_array_elements(OLD.roster->'Seats') s WHERE s->>'State'='confirmed';
        END IF;
        FOR item IN SELECT s FROM jsonb_array_elements(NEW.roster->'Seats') s
                    WHERE s->>'State'='refund_requested'
                      AND NOT EXISTS (SELECT FROM jsonb_array_elements(OLD.roster->'Seats') prev
                        WHERE prev->>'Id'=s->>'Id' AND prev->>'State'='refund_requested')
        LOOP
            INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court)
            VALUES(NEW.tenant,NEW.venue,item->>'Actor','refund_requested',NEW.starts,NEW.court);
        END LOOP;
    END IF;
    RETURN NULL;
END $$;
ALTER FUNCTION club.enqueue_notice() OWNER TO club_publish;
CREATE TRIGGER booking_event AFTER INSERT ON club.receipt FOR EACH ROW EXECUTE FUNCTION club.enqueue_notice();
CREATE TRIGGER line_event AFTER UPDATE ON club.court_line FOR EACH ROW EXECUTE FUNCTION club.enqueue_notice();
CREATE TRIGGER game_event AFTER UPDATE ON club.game FOR EACH ROW EXECUTE FUNCTION club.enqueue_notice();
