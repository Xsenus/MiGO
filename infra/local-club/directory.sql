-- Synthetic memberships for this disposable fixture. No contacts or free-form notes.
CREATE ROLE club_directory NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_directory;
GRANT EXECUTE ON FUNCTION club.staff_id(),club.actor(),club.scoped(int,int),club.allowed(int,int) TO club_directory;
GRANT SELECT,UPDATE(archived,card_version) ON club.access TO club_directory;
CREATE POLICY directory_read ON club.access FOR SELECT TO club_directory USING (club.scoped(tenant,venue));
CREATE POLICY directory_write ON club.access FOR UPDATE TO club_directory
    USING (club.scoped(tenant,venue)) WITH CHECK (club.scoped(tenant,venue) AND
      (club.actor()='admin' AND actor IN ('player','guest') OR
       club.actor()='owner' AND actor IN ('player','guest','coach','finance')));

CREATE TABLE club.profile_event (
    staff_id int NOT NULL DEFAULT club.staff_id(),
    tenant int NOT NULL, venue int NOT NULL, subject text NOT NULL, revision int NOT NULL CHECK(revision>1),
    actor text NOT NULL, request_id uuid NOT NULL, archived boolean NOT NULL, reason text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (tenant,venue,subject,revision), UNIQUE (tenant,venue,actor,staff_id,request_id),
    CHECK (archived AND reason IN ('request','inactive','ended') OR NOT archived AND reason='restore'),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor),
    FOREIGN KEY(tenant,venue,subject) REFERENCES club.access(tenant,venue,actor)
);
ALTER TABLE club.profile_event ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.profile_event FORCE ROW LEVEL SECURITY;
GRANT SELECT,INSERT ON club.profile_event TO club_directory;
CREATE POLICY directory_audit ON club.profile_event TO club_directory
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin'))
    WITH CHECK (club.allowed(tenant,venue) AND club.actor()=actor AND actor IN ('owner','admin'));

GRANT SELECT(tenant,venue,id,number,starts,ends,customer,coach,court,status) ON club.entry TO club_directory;
GRANT SELECT(tenant,venue,id,starts,roster) ON club.game TO club_directory;
GRANT SELECT(tenant,venue,starts,coach,offered_to,expires,waiting) ON club.court_line TO club_directory;
CREATE POLICY directory_visits ON club.entry FOR SELECT TO club_directory
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin'));
CREATE POLICY directory_seats ON club.game FOR SELECT TO club_directory
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin'));
CREATE POLICY directory_lines ON club.court_line FOR SELECT TO club_directory
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin'));

-- The pre-login selector lists only the configured synthetic clients. It has no history access.
CREATE FUNCTION club.available_profiles(t int,v int) RETURNS SETOF text
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT a.actor FROM club.access a WHERE a.tenant=t AND a.venue=v AND club.allowed(t,v)
      AND a.enabled AND NOT a.archived AND (a.actor='coach' OR
        (a.actor IN ('player','guest') AND club.actor() IN ('admin','visitor','owner')))
    ORDER BY a.actor DESC
$$;
ALTER FUNCTION club.available_profiles(int,int) OWNER TO club_directory;

-- Hold the same shared lock as authorization until the dependent reservation commits.
CREATE FUNCTION club.admit_profile(t int,v int,p_subject text) RETURNS boolean
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT a.enabled AND NOT a.archived FROM club.access a
    WHERE a.tenant=t AND a.venue=v AND a.actor=p_subject AND club.allowed(t,v)
      AND (p_subject='coach' OR (p_subject IN ('player','guest') AND club.actor()='admin')) FOR SHARE
$$;
ALTER FUNCTION club.admit_profile(int,int,text) OWNER TO club_directory;
GRANT EXECUTE ON FUNCTION club.available_profiles(int,int),club.admit_profile(int,int,text) TO club_runtime,club_play;

CREATE FUNCTION club.card_blocker(t int,v int,p_subject text) RETURNS text
LANGUAGE sql STABLE SET search_path = pg_catalog, club AS $$
    SELECT CASE
    WHEN EXISTS (SELECT FROM club.entry e WHERE e.tenant=t AND e.venue=v AND e.ends>statement_timestamp()
        AND e.status IN ('confirmed','attended') AND (e.customer=p_subject OR (p_subject='coach' AND e.coach)))
      THEN 'booking'
    WHEN EXISTS (SELECT FROM club.game g WHERE g.tenant=t AND g.venue=v AND g.starts+interval '1 hour'>statement_timestamp()
        AND g.roster->>'Phase'<>'cancelled' AND
          (g.roster->'Seats' @> jsonb_build_array(jsonb_build_object('Actor',p_subject,'State','confirmed'))
           OR g.starts>statement_timestamp() AND (g.roster#>'{Queue,Waiting}' ? p_subject
             OR (g.roster#>>'{Queue,Offer,Actor}'=p_subject AND
                 (g.roster#>>'{Queue,Offer,Until}')::timestamptz>statement_timestamp()))))
      THEN 'game'
    WHEN EXISTS (SELECT FROM club.court_line l WHERE l.tenant=t AND l.venue=v AND l.starts>statement_timestamp()
        AND (l.waiting->'Waiting' ? p_subject OR (l.offered_to=p_subject AND l.expires>statement_timestamp())
          OR (p_subject='coach' AND l.coach AND (jsonb_array_length(l.waiting->'Waiting')>0 OR l.expires>statement_timestamp()))))
      THEN 'line' END
$$;
ALTER FUNCTION club.card_blocker(int,int,text) OWNER TO club_directory;

-- Same bounded projection for the card and every continuation. One extra
-- customer row answers "is there an older page?" without a separate count.
CREATE FUNCTION club.card_events(t int,v int,person text,prior bigint) RETURNS jsonb
LANGUAGE sql STABLE SET search_path = pg_catalog, club AS $$
    SELECT coalesce(jsonb_agg(ev ORDER BY ev.revision DESC),'[]'::jsonb) FROM (
        SELECT h.actor,h.revision,h.reason,h.recorded_at AS at FROM club.profile_event h
        WHERE h.tenant=t AND h.venue=v AND h.subject=person AND h.revision<prior
        ORDER BY h.revision DESC LIMIT CASE WHEN person IN ('player','guest') THEN 7 ELSE 6 END
    ) ev
$$;
ALTER FUNCTION club.card_events(int,int,text,bigint) OWNER TO club_directory;

CREATE FUNCTION club.card_visits(t int,v int,person text,prior timestamptz,ref bigint) RETURNS jsonb
LANGUAGE sql STABLE SET search_path = pg_catalog, club AS $$
    SELECT coalesce(jsonb_agg(visit ORDER BY visit.starts DESC,visit.number DESC),'[]'::jsonb) FROM (
        SELECT e.number,e.starts,e.court,
          CASE WHEN person IN ('player','guest') AND g.id IS NOT NULL AND
            NOT g.roster->'Seats' @> jsonb_build_array(jsonb_build_object('Actor',person,'State','confirmed'))
            THEN 'cancelled' ELSE e.status END AS status,e.customer='openplay' AS game
        FROM club.entry e LEFT JOIN club.game g ON (g.tenant,g.venue,g.id)=(e.tenant,e.venue,e.id)
        WHERE e.tenant=t AND e.venue=v AND (e.starts,e.number)<(prior,ref)
          AND (person='coach' AND e.coach OR person IN ('player','guest') AND
            (e.customer=person OR g.roster->'Seats' @> jsonb_build_array(jsonb_build_object('Actor',person))))
        ORDER BY e.starts DESC,e.number DESC LIMIT CASE WHEN person IN ('player','guest') THEN 6 ELSE 5 END
    ) visit
$$;
ALTER FUNCTION club.card_visits(int,int,text,timestamptz,bigint) OWNER TO club_directory;

CREATE FUNCTION club.customer_history(t int,v int,person text,part text,prior timestamptz,ref bigint)
RETURNS TABLE(revision int,items jsonb)
LANGUAGE sql STABLE STRICT SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT a.card_version,CASE WHEN part='events' THEN club.card_events(t,v,person,ref)
        ELSE club.card_visits(t,v,person,prior,ref) END
    FROM club.access a WHERE a.tenant=t AND a.venue=v AND a.enabled AND a.actor=person
      AND person IN ('player','guest') AND part IN ('visits','events') AND ref>0
      AND club.allowed(t,v) AND club.actor() IN ('admin','owner')
$$;
ALTER FUNCTION club.customer_history(int,int,text,text,timestamptz,bigint) OWNER TO club_directory;
GRANT EXECUTE ON FUNCTION club.customer_history(int,int,text,text,timestamptz,bigint) TO club_runtime;

-- Only the original personal assignment can recover its own committed change.
CREATE FUNCTION club.card_outcome(t int,v int,p_key uuid)
RETURNS TABLE(subject text,revision int,archived boolean)
LANGUAGE sql STABLE STRICT SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT e.subject,e.revision,e.archived FROM club.profile_event e
    WHERE e.tenant=t AND e.venue=v AND e.actor=club.actor() AND e.staff_id=club.staff_id() AND e.request_id=p_key
      AND e.subject IN ('player','guest') AND club.allowed(t,v)
      AND club.actor() IN ('owner','admin') AND club.staff_id()>0
$$;
ALTER FUNCTION club.card_outcome(int,int,uuid) OWNER TO club_directory;
GRANT EXECUTE ON FUNCTION club.card_outcome(int,int,uuid) TO club_runtime;

CREATE FUNCTION club.directory_items(t int,v int)
RETURNS TABLE(subject text,archived boolean,revision int,can_manage boolean,blocker text,events jsonb,visits jsonb)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT a.actor,a.archived,a.card_version,
      a.actor IN ('player','guest') OR (club.actor()='owner' AND a.actor IN ('coach','finance')),
      CASE WHEN NOT a.archived THEN club.card_blocker(t,v,a.actor) END,
      club.card_events(t,v,a.actor,9223372036854775807),
      club.card_visits(t,v,a.actor,'infinity',9223372036854775807)
    FROM club.access a WHERE a.tenant=t AND a.venue=v AND club.allowed(t,v) AND a.enabled
      AND club.actor() IN ('admin','owner') AND (a.actor IN ('player','guest','admin','coach') OR
         (club.actor()='owner' AND a.actor IN ('owner','finance')))
    ORDER BY array_position(ARRAY['player','guest','coach','admin','finance','owner'],a.actor)
$$;
ALTER FUNCTION club.directory_items(int,int) OWNER TO club_directory;

CREATE FUNCTION club.change_card(t int,v int,p_subject text,p_revision int,p_archive boolean,p_reason text,p_key uuid)
RETURNS text LANGUAGE plpgsql VOLATILE STRICT SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    prior club.profile_event%ROWTYPE;
    card club.access%ROWTYPE;
    blocker text;
BEGIN
    IF NOT club.allowed(t,v) OR club.actor() NOT IN ('admin','owner') OR
       NOT (p_subject IN ('player','guest') OR club.actor()='owner' AND p_subject IN ('coach','finance'))
    THEN RETURN 'denied'; END IF;
    IF p_revision<1 OR p_key='00000000-0000-0000-0000-000000000000' OR NOT (
      NOT p_archive AND p_reason='restore' OR p_archive AND
      (p_subject IN ('player','guest') AND p_reason IN ('request','inactive') OR
       p_subject IN ('finance','coach') AND p_reason='ended'))
    THEN RETURN 'invalid'; END IF;

    PERFORM pg_advisory_xact_lock(hashtextextended('club:card:'||club.actor()||p_key::text,0));
    SELECT * INTO prior FROM club.profile_event h
      WHERE h.tenant=t AND h.venue=v AND h.actor=club.actor() AND h.staff_id=club.staff_id() AND h.request_id=p_key;
    IF FOUND THEN
      IF (prior.subject,prior.revision-1,prior.archived,prior.reason)=(p_subject,p_revision,p_archive,p_reason)
      THEN RETURN 'duplicate'; END IF;
      RETURN 'invalid';
    END IF;
    SELECT * INTO card FROM club.access a WHERE a.tenant=t AND a.venue=v AND a.actor=p_subject FOR UPDATE;
    IF NOT FOUND OR NOT card.enabled THEN RETURN 'denied'; END IF;
    IF card.card_version<>p_revision OR card.archived=p_archive THEN RETURN 'stale'; END IF;
    -- Separate statement in a volatile function sees commitments made while waiting for the row.
    IF p_archive THEN
      blocker := club.card_blocker(t,v,p_subject);
      IF blocker IS NOT NULL THEN RETURN blocker; END IF;
    END IF;
    UPDATE club.access SET archived=p_archive,card_version=card_version+1
      WHERE tenant=t AND venue=v AND actor=p_subject;
    INSERT INTO club.profile_event(tenant,venue,actor,subject,revision,request_id,archived,reason)
      VALUES(t,v,club.actor(),p_subject,p_revision+1,p_key,p_archive,p_reason);
    RETURN 'applied';
END $$;
ALTER FUNCTION club.change_card(int,int,text,int,boolean,text,uuid) OWNER TO club_directory;
GRANT EXECUTE ON FUNCTION club.directory_items(int,int),club.change_card(int,int,text,int,boolean,text,uuid) TO club_runtime;
