-- Only for disposable copy tests. Previous reader from 657b41a, without any data changes.
BEGIN;
DROP FUNCTION club.card_outcome(int,int,uuid);
CREATE OR REPLACE FUNCTION club.directory_items(t int,v int)
RETURNS TABLE(subject text,archived boolean,revision int,can_manage boolean,blocker text,events jsonb,visits jsonb)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT a.actor,a.archived,a.card_version,
      a.actor IN ('player','guest') OR (club.actor()='owner' AND a.actor IN ('coach','finance')),
      CASE WHEN NOT a.archived THEN club.card_blocker(t,v,a.actor) END,
      COALESCE((SELECT jsonb_agg(ev ORDER BY ev.revision DESC) FROM (
        SELECT h.actor,h.revision,h.reason,h.recorded_at AS at FROM club.profile_event h
        WHERE h.tenant=t AND h.venue=v AND h.subject=a.actor ORDER BY h.revision DESC LIMIT 6) ev),'[]'::jsonb),
      COALESCE((SELECT jsonb_agg(visit ORDER BY visit.starts DESC,visit.number DESC) FROM (
        SELECT e.number,e.starts,e.court,
          CASE WHEN a.actor IN ('player','guest') AND g.id IS NOT NULL AND
            NOT g.roster->'Seats' @> jsonb_build_array(jsonb_build_object('Actor',a.actor,'State','confirmed'))
            THEN 'cancelled' ELSE e.status END AS status,e.customer='openplay' AS game
        FROM club.entry e LEFT JOIN club.game g ON (g.tenant,g.venue,g.id)=(e.tenant,e.venue,e.id)
        WHERE e.tenant=t AND e.venue=v AND (a.actor='coach' AND e.coach OR a.actor IN ('player','guest') AND
          (e.customer=a.actor OR g.roster->'Seats' @> jsonb_build_array(jsonb_build_object('Actor',a.actor))))
        ORDER BY e.starts DESC,e.number DESC LIMIT 5) visit),'[]'::jsonb)
    FROM club.access a WHERE a.tenant=t AND a.venue=v AND club.allowed(t,v) AND a.enabled
      AND club.actor() IN ('admin','owner') AND (a.actor IN ('player','guest','admin','coach') OR
         (club.actor()='owner' AND a.actor IN ('owner','finance')))
    ORDER BY array_position(ARRAY['player','guest','coach','admin','finance','owner'],a.actor)
$$;
DROP FUNCTION club.customer_history(int,int,text,text,timestamptz,bigint);
DROP FUNCTION club.card_visits(int,int,text,timestamptz,bigint);
DROP FUNCTION club.card_events(int,int,text,bigint);
COMMIT;
