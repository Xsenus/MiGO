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

-- Simulate separate provider results for ordinary early cancellations and paid seats.
-- No role reachable from an HTTP request has INSERT or EXECUTE on this path.
CREATE ROLE club_simulator NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_simulator;
GRANT EXECUTE ON FUNCTION club.scoped(int,int) TO club_simulator;
CREATE POLICY simulate_booking ON club.entry FOR SELECT TO club_simulator USING(club.scoped(tenant,venue));
CREATE POLICY simulate_receipt ON club.receipt FOR SELECT TO club_simulator USING(club.scoped(tenant,venue));
CREATE POLICY simulate_refunds ON club.refund_ack TO club_simulator
    USING(club.scoped(tenant,venue)) WITH CHECK(club.scoped(tenant,venue));
GRANT SELECT(tenant,venue,id,number,version,customer,price,currency,payment,status,provider) ON club.entry TO club_simulator;
GRANT EXECUTE ON FUNCTION club.lock_payment(int,int,text,uuid,uuid,text,uuid,int,text,bigint) TO club_simulator;
GRANT SELECT(tenant,venue,entry_id,actor,request_id,version,action,snapshot,recorded_at) ON club.receipt TO club_simulator;
GRANT SELECT,INSERT ON club.refund_ack TO club_simulator;
CREATE POLICY simulate_game ON club.game FOR SELECT TO club_simulator USING(club.scoped(tenant,venue));
CREATE POLICY simulate_game_history ON club.play_log FOR SELECT TO club_simulator USING(club.scoped(tenant,venue));
CREATE POLICY simulate_game_requests ON club.game_refund FOR SELECT TO club_simulator USING(club.scoped(tenant,venue));
CREATE POLICY simulate_game_ack ON club.game_refund_ack TO club_simulator
    USING(club.scoped(tenant,venue)) WITH CHECK(club.scoped(tenant,venue));
GRANT SELECT(tenant,venue,id,revision,roster) ON club.game TO club_simulator;
GRANT SELECT(tenant,venue,game_id,seat_id,action,actor,request_id,amount,revision,released,provider) ON club.play_log TO club_simulator;
GRANT SELECT ON club.game_refund TO club_simulator;
GRANT SELECT,INSERT ON club.game_refund_ack TO club_simulator;
CREATE FUNCTION club.simulate_refunds(t int, v int) RETURNS void
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    INSERT INTO club.refund_ack(tenant,venue,entry_id,version,customer,amount,currency,provider)
    SELECT e.tenant,e.venue,e.id,e.version,e.customer,e.price,e.currency,e.provider
    FROM club.entry e JOIN club.receipt r
      ON (r.tenant,r.venue,r.entry_id,r.version)=(e.tenant,e.venue,e.id,e.version)
    WHERE e.tenant=t AND e.venue=v AND e.status='cancelled' AND e.payment='requested'
      AND r.action='cancel' AND r.recorded_at<=statement_timestamp()-interval '4 seconds'
      AND r.snapshot @> jsonb_build_object('tenant',t,'venue',v,'number',e.number,
          'id',e.id,'customer',e.customer,'price',e.price,
          'provider',e.provider,'currency',e.currency,'version',e.version,'status','cancelled','payment','requested')
      -- The same unique, contiguous command versions as in reconciliation are required for settlement.
      AND (SELECT count(*)=e.version AND min(h.version)=1 AND max(h.version)=e.version
                  AND count(*) FILTER (WHERE h.action='pay')=1
           FROM club.receipt h WHERE (h.tenant,h.venue,h.entry_id)=(t,v,e.id))
      AND EXISTS (SELECT FROM club.receipt p WHERE (p.tenant,p.venue,p.entry_id)=(t,v,e.id)
          AND p.action='pay' AND p.version<e.version AND p.actor=e.customer
          AND club.lock_payment(t,v,'booking',e.id,e.id,p.actor,p.request_id,p.version,e.provider,e.price)
          AND p.snapshot @> jsonb_build_object('tenant',t,'venue',v,'number',e.number,
            'id',e.id,'customer',e.customer,'price',e.price,'currency',e.currency,
            'provider',e.provider,'version',p.version,'status','confirmed','payment','paid')
          -- The paid service is the immediately preceding book/move, even after a later transfer.
          AND EXISTS (
              SELECT FROM club.receipt q
              WHERE (q.tenant,q.venue,q.entry_id,q.version)=(t,v,e.id,p.version-1)
                AND q.action=CASE WHEN q.version=1 THEN 'book' ELSE 'move' END
                AND q.actor IN (e.customer,'admin')
                AND q.snapshot @> jsonb_build_object('payment','unpaid','version',q.version)
                AND q.snapshot->>'provider' IS NULL
                AND (q.snapshot - ARRAY['version','provider','payment','pricing'])
                  = (p.snapshot - ARRAY['version','provider','payment'])
                AND (NOT (q.snapshot ? 'pricing') OR (
                    q.snapshot->'pricing' @> jsonb_build_object(
                        'format',1,'tenant',t,'venue',v,'entry',e.id,'version',q.version,
                        'amounts',jsonb_build_object('currency','RUB','total',e.price))
                    AND q.snapshot @@ 'strict
                        $.pricing.tariffRevision > 0 &&
                        $.pricing.tariffRevision.floor() == $.pricing.tariffRevision &&
                        $.pricing.amounts.court >= 1 && $.pricing.amounts.court <= 100000000 &&
                        $.pricing.amounts.court.floor() == $.pricing.amounts.court &&
                        (($.coach == false && $.pricing.amounts.coach == null && $.pricing.amounts.court == $.price) ||
                         ($.coach == true && $.pricing.amounts.coach >= 0 && $.pricing.amounts.coach <= 100000000 &&
                          $.pricing.amounts.court + $.pricing.amounts.coach == $.price))'))))
      AND NOT EXISTS (SELECT FROM club.refund_ack a WHERE (a.tenant,a.venue,a.entry_id)=(t,v,e.id))
    ORDER BY r.recorded_at,e.id LIMIT 8 ON CONFLICT DO NOTHING;

    INSERT INTO club.game_refund_ack(tenant,venue,game_id,seat_id,customer,amount,release_revision,currency,provider)
    SELECT t,v,f.game_id,f.seat_id,f.customer,f.amount,f.release_revision,e.currency,purchase.provider
    FROM club.game_refund f
    JOIN club.game g ON (g.tenant,g.venue,g.id)=(t,v,f.game_id)
    JOIN club.entry e ON (e.tenant,e.venue,e.id)=(t,v,f.game_id)
    JOIN club.play_log purchase ON (purchase.tenant,purchase.venue,purchase.game_id,purchase.seat_id)
        =(t,v,f.game_id,f.seat_id)
    JOIN club.play_log removal ON (removal.tenant,removal.venue,removal.game_id,removal.revision)
        =(t,v,f.game_id,f.release_revision)
    WHERE f.tenant=t AND f.venue=v AND f.requested_at<=statement_timestamp()-interval '20 seconds'
      AND e.customer='openplay' AND e.currency='RUB' AND e.status IN ('confirmed','cancelled')
      AND (e.status='cancelled')=(g.roster->>'Phase'='cancelled')
      AND purchase.action IN ('join','accept') AND purchase.actor=f.customer AND purchase.amount=f.amount
      AND club.lock_payment(t,v,'seat',f.game_id,f.seat_id,purchase.actor,purchase.request_id,purchase.revision,purchase.provider,f.amount)
      AND purchase.revision<f.release_revision AND f.release_revision<=g.revision
      AND f.seat_id=ANY(removal.released)
      AND ((removal.action='cancel' AND removal.actor='admin' AND e.status='cancelled')
           OR (removal.action='leave' AND removal.actor=f.customer))
      AND g.roster->'Terms' @> jsonb_build_object('Fee',f.amount)
      AND g.roster->'Seats' @> jsonb_build_array(jsonb_build_object(
            'Id',f.seat_id,'Actor',f.customer,'Amount',f.amount,'State','refund_requested'))
      AND (SELECT count(*) FROM jsonb_array_elements(g.roster->'Seats') s
           WHERE s->>'Id'=f.seat_id::text)=1
      AND NOT EXISTS (SELECT FROM club.game_refund_ack a WHERE
          (a.tenant,a.venue,a.game_id,a.seat_id)=(t,v,f.game_id,f.seat_id))
    ORDER BY f.requested_at,f.game_id,f.seat_id LIMIT 8 ON CONFLICT DO NOTHING
$$;
ALTER FUNCTION club.simulate_refunds(int,int) OWNER TO club_simulator;
GRANT EXECUTE ON FUNCTION club.simulate_refunds(int,int) TO club_dispatch;
