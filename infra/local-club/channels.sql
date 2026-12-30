-- No network. A durable, independent simulator consumes committed inbox records.
CREATE ROLE club_channels NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_channels;
GRANT EXECUTE ON FUNCTION club.scoped(int,int) TO club_channels;
GRANT SELECT ON club.inbox TO club_channels;
CREATE POLICY channel_input ON club.inbox FOR SELECT TO club_channels USING (club.scoped(tenant,venue));

CREATE TABLE club.channel_plan (
    staff_id int NOT NULL DEFAULT club.staff_id(),
    tenant int NOT NULL, venue int NOT NULL, actor text NOT NULL,
    revision int NOT NULL CHECK(revision>0), request_id uuid NOT NULL,
    card_version int NOT NULL CHECK(card_version>0),
    telegram text NOT NULL, max_mode text NOT NULL,
    preferred text NOT NULL CHECK(preferred IN ('telegram','max')),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,venue,actor,revision), UNIQUE (tenant,venue,actor,staff_id,request_id),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor),
    CHECK ((actor='owner' AND preferred='telegram' AND telegram IN ('off','delivered','failed','unknown')
            AND max_mode IN ('off','delivered','failed','unknown')) OR
           (actor IN ('player','guest','admin') AND telegram IN ('off','allow') AND max_mode IN ('off','allow')))
);
INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred)
SELECT tenant,venue,actor,1,gen_random_uuid(),card_version,'off','off','telegram'
FROM club.access WHERE actor IN ('owner','player','guest','admin');
ALTER TABLE club.channel_plan ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.channel_plan FORCE ROW LEVEL SECURITY;
CREATE POLICY my_plan ON club.channel_plan FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND actor IN ('owner',club.actor()));
CREATE POLICY change_my_plan ON club.channel_plan FOR INSERT TO club_runtime
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND
      card_version=(SELECT a.card_version FROM club.access a WHERE a.tenant=channel_plan.tenant
        AND a.venue=channel_plan.venue AND a.actor=club.actor()));
CREATE POLICY route_plan ON club.channel_plan FOR SELECT TO club_channels USING (club.scoped(tenant,venue));
GRANT SELECT,INSERT ON club.channel_plan TO club_runtime;
GRANT SELECT ON club.channel_plan TO club_channels;

-- A clock tick can cover revocation and re-grant. Bind both versions at publication,
-- before the inbox worker can be delayed. No matching scope means inbox only.
ALTER TABLE club.outbox ADD COLUMN owner_revision int, ADD COLUMN recipient_revision int;
CREATE FUNCTION club.capture_channel_revisions() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, club AS $$
BEGIN
    SELECT
        (SELECT revision FROM club.channel_plan
         WHERE tenant=NEW.tenant AND venue=NEW.venue AND actor='owner' ORDER BY revision DESC LIMIT 1),
        (SELECT revision FROM club.channel_plan
         WHERE tenant=NEW.tenant AND venue=NEW.venue AND actor=NEW.recipient ORDER BY revision DESC LIMIT 1)
    INTO NEW.owner_revision,NEW.recipient_revision;
    RETURN NEW;
END $$;
ALTER FUNCTION club.capture_channel_revisions() OWNER TO club_channels;
CREATE TRIGGER capture_channel_revisions BEFORE INSERT ON club.outbox
    FOR EACH ROW EXECUTE FUNCTION club.capture_channel_revisions();
CREATE POLICY channel_versions ON club.outbox FOR SELECT TO club_channels USING (club.scoped(tenant,venue));
GRANT SELECT(tenant,venue,id,recipient,owner_revision,recipient_revision) ON club.outbox TO club_channels;

-- Skip is also a terminal decision. An old event cannot be sent after a later opt-in.
CREATE TABLE club.delivery (
    tenant int NOT NULL, venue int NOT NULL, event_id uuid NOT NULL,
    attempt int NOT NULL CHECK(attempt IN (1,2)), channel text NOT NULL,
    outcome text NOT NULL, resolution text CHECK(resolution IS NULL OR (resolution IN ('failed','delivered') AND outcome='unknown')),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(tenant,venue,event_id,attempt), UNIQUE(tenant,venue,event_id,channel),
    FOREIGN KEY(tenant,venue,event_id) REFERENCES club.inbox(tenant,venue,id),
    CHECK (channel='none' AND outcome='skipped' OR
           channel IN ('telegram','max') AND outcome IN ('delivered','failed','unknown'))
);
ALTER TABLE club.delivery ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.delivery FORCE ROW LEVEL SECURITY;
GRANT SELECT,INSERT,UPDATE(resolution) ON club.delivery TO club_channels;
CREATE POLICY channel_decision ON club.delivery TO club_channels
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue));
CREATE POLICY my_attempts ON club.delivery FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND EXISTS (SELECT FROM club.inbox i WHERE
       (i.tenant,i.venue,i.id)=(delivery.tenant,delivery.venue,delivery.event_id)));
GRANT SELECT ON club.delivery TO club_runtime;

-- Only the isolated simulator can hold a recipient grant for the decision transaction.
CREATE FUNCTION club.delivery_version(t int,v int,p_actor text) RETURNS int
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT card_version FROM club.access WHERE tenant=t AND venue=v AND actor=p_actor
      AND enabled AND NOT archived AND club.scoped(t,v) FOR SHARE
$$;
ALTER FUNCTION club.delivery_version(int,int,text) OWNER TO club_directory;
GRANT EXECUTE ON FUNCTION club.delivery_version(int,int,text) TO club_channels;

-- A damaged legacy row may not even name a recipient with a plan.
-- An absent preference yields a terminal skip for this row only.
-- Any second attempt is terminal, even when the first row is missing.
-- Never reconstruct an earlier send or let it block the rest of the batch.
CREATE FUNCTION club.simulate_channels(t int,v int) RETURNS int
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    cfg club.channel_plan%ROWTYPE;
    pref club.channel_plan%ROWTYPE;
    item record;
    route text;
    response text;
    can_tg boolean;
    can_max boolean;
    processed int := 0;
BEGIN
    IF club.scoped(t,v) IS NOT TRUE THEN RETURN 0; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('club:channels:'||t||':'||v,0));
    SELECT * INTO STRICT cfg FROM club.channel_plan WHERE tenant=t AND venue=v AND actor='owner'
      ORDER BY revision DESC LIMIT 1;
    FOR item IN
        SELECT i.id,i.recipient,i.created,i.expires,d.channel AS first_channel,
               o.owner_revision,o.recipient_revision
        FROM club.inbox i LEFT JOIN club.outbox o
          ON (o.tenant,o.venue,o.id,o.recipient)=(i.tenant,i.venue,i.id,i.recipient)
        LEFT JOIN club.delivery d
          ON (d.tenant,d.venue,d.event_id,d.attempt)=(i.tenant,i.venue,i.id,1)
        WHERE i.tenant=t AND i.venue=v AND (d.event_id IS NULL OR coalesce(d.resolution,d.outcome)='failed')
          AND NOT EXISTS (SELECT FROM club.delivery r
              WHERE (r.tenant,r.venue,r.event_id,r.attempt)=(i.tenant,i.venue,i.id,2))
        ORDER BY i.created,i.id LIMIT 16
    LOOP
        SELECT * INTO pref FROM club.channel_plan WHERE tenant=t AND venue=v AND actor=item.recipient
          ORDER BY revision DESC LIMIT 1;
        route := 'none';
        response := 'skipped';
        IF pref.revision=item.recipient_revision AND cfg.revision=item.owner_revision
          AND pref.recorded_at<=item.created AND cfg.recorded_at<=item.created
          AND pref.card_version=club.delivery_version(t,v,item.recipient)
          AND (item.expires IS NULL OR item.expires>clock_timestamp()) THEN
            can_tg := cfg.telegram<>'off' AND pref.telegram='allow' AND item.first_channel IS DISTINCT FROM 'telegram';
            can_max := cfg.max_mode<>'off' AND pref.max_mode='allow' AND item.first_channel IS DISTINCT FROM 'max';
            IF can_tg AND (pref.preferred='telegram' OR NOT can_max) THEN
                route := 'telegram';
                response := cfg.telegram;
            ELSIF can_max THEN
                route := 'max';
                response := cfg.max_mode;
            END IF;
        END IF;
        INSERT INTO club.delivery(tenant,venue,event_id,attempt,channel,outcome)
        VALUES(t,v,item.id,CASE WHEN item.first_channel IS NULL THEN 1 ELSE 2 END,route,response);
        processed := processed+1;
    END LOOP;
    RETURN processed;
END $$;
ALTER FUNCTION club.simulate_channels(int,int) OWNER TO club_channels;

-- Model a late acknowledgement. No HTTP caller has this privilege. The first final result wins.
CREATE FUNCTION club.resolve_channel(t int,v int,p_event uuid,p_channel text,p_result text) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
BEGIN
    IF club.scoped(t,v) IS NOT TRUE OR p_result IS NULL OR p_result NOT IN ('failed','delivered')
    THEN RETURN false; END IF;
    -- A late failure cannot retroactively justify an existing second send.
    UPDATE club.delivery d SET resolution=p_result
      WHERE d.tenant=t AND d.venue=v AND d.event_id=p_event AND d.channel=p_channel
        AND d.outcome='unknown' AND d.resolution IS NULL
        AND ((d.attempt=1 AND NOT EXISTS (SELECT FROM club.delivery b
                WHERE (b.tenant,b.venue,b.event_id,b.attempt)=(t,v,p_event,2)))
          OR (d.attempt=2 AND EXISTS (SELECT FROM club.delivery a
                WHERE (a.tenant,a.venue,a.event_id,a.attempt)=(t,v,p_event,1)
                  AND coalesce(a.resolution,a.outcome)='failed')));
    RETURN FOUND;
END $$;
ALTER FUNCTION club.resolve_channel(int,int,uuid,text,text) OWNER TO club_channels;
GRANT EXECUTE ON FUNCTION club.simulate_channels(int,int),club.resolve_channel(int,int,uuid,text,text) TO club_dispatch;
