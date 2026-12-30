-- A decision only covers the same evidence as the current dispute_snapshot.
-- This lookup is internal to the report role. No raw stamp leaves that role.
CREATE FUNCTION club.last_dispute(t int,v int,entry_ref bigint,seat bigint)
RETURNS bytea LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT d.stamp FROM club.dispute_decision d
    WHERE (d.tenant,d.venue,d.entry_ref,d.seat)=(t,v,$3,$4)
      AND club.actor()='owner' AND club.scoped(t,v)
    ORDER BY d.sequence DESC LIMIT 1
$$;
ALTER FUNCTION club.last_dispute(int,int,bigint,bigint) OWNER TO club_history_reader;
REVOKE ALL ON FUNCTION club.last_dispute(int,int,bigint,bigint) FROM PUBLIC,club_runtime;
GRANT EXECUTE ON FUNCTION club.last_dispute(int,int,bigint,bigint) TO club_reports;

-- All three sets of counts share the same booking / historical seat selection.
-- Keep documents separate from records. Only a flagged receipt creates a case
-- on its own. A declined or unanswered receipt alone cannot be closed.
CREATE FUNCTION club.owner_decision_review(t int,v int,first_slot timestamptz,until_slot timestamptz)
RETURNS TABLE(reason text,bookings int,seats int,documents bigint,confirmed bigint,pending bigint,
              unknown_count bigint,declined bigint,flagged bigint,records bigint,unreviewed bigint,
              reopened bigint,closed bigint)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp SET timezone = 'UTC' AS $$
    WITH access AS MATERIALIZED (
        SELECT 1 WHERE club.actor()='owner' AND club.allowed(t,v)
          AND isfinite(first_slot) AND isfinite(until_slot)
          AND (first_slot AT TIME ZONE 'Asia/Novosibirsk')::time=time '00:00'
          AND until_slot-first_slot IN (interval '24 hours',interval '168 hours')
    ), permitted AS MATERIALIZED (
        SELECT 1 FROM club.dispute_rights(t,v) r WHERE r.permitted AND EXISTS(SELECT FROM access)
    ), checked AS MATERIALIZED (
        SELECT b.ref,b.slot,0::bigint AS seat,'booking' AS kind,b.entry_key,b.entry_key AS item_key,
               b.amount,b.state,b.payment_state,b.provider,b.reason
        FROM club.booking_review_rows(t,v,first_slot,until_slot,0,true) b
        WHERE EXISTS(SELECT FROM access)
        UNION ALL
        SELECT s.ref,s.slot,s.seat_no,'seat',s.entry_key,s.item_key,s.amount,s.state,s.payment_state,s.provider,s.reason
        FROM club.seat_review_rows(t,v,first_slot,until_slot,0,0,true) s
        WHERE EXISTS(SELECT FROM access)
    ), reasons AS (
        SELECT c.reason,count(*) FILTER (WHERE c.seat=0)::int AS bookings,
               count(*) FILTER (WHERE c.seat>0)::int AS seats
        FROM checked c GROUP BY GROUPING SETS ((c.reason),())
        HAVING GROUPING(c.reason)=1 OR c.reason IS NOT NULL
    ), orders AS MATERIALIZED (
        SELECT c.* FROM checked c WHERE EXISTS (SELECT FROM club.payment_evidence p
            WHERE (p.tenant,p.venue,p.kind,p.entry_id,p.item_id)=(t,v,c.kind,c.entry_key,c.item_key))
    ), receipts AS MATERIALIZED (
        SELECT o.ref,o.seat,count(*) AS documents,
               count(*) FILTER (WHERE d.status='confirmed' AND d.reason IS NULL) AS confirmed,
               count(*) FILTER (WHERE d.status='pending' AND d.reason IS NULL) AS pending,
               count(*) FILTER (WHERE d.status='unknown' AND d.reason IS NULL) AS unknown_count,
               count(*) FILTER (WHERE d.status='declined' AND d.reason IS NULL) AS declined,
               count(d.reason) AS flagged,jsonb_agg(to_jsonb(d) ORDER BY d.ordinal) AS details
        FROM orders o CROSS JOIN LATERAL club.order_cash(t,v,o.kind,o.entry_key,o.item_key) d
        GROUP BY o.ref,o.seat
    ), cash AS (
        SELECT coalesce(sum(documents),0)::bigint,coalesce(sum(confirmed),0)::bigint,
               coalesce(sum(pending),0)::bigint,coalesce(sum(unknown_count),0)::bigint,
               coalesce(sum(declined),0)::bigint,coalesce(sum(flagged),0)::bigint FROM receipts
    ), cases AS MATERIALIZED (
        SELECT c.*,d.details,club.last_dispute(t,v,c.ref,c.seat) AS prior
        FROM checked c LEFT JOIN receipts d USING(ref,seat)
        WHERE (c.reason IS NOT NULL OR d.flagged>0) AND EXISTS(SELECT FROM permitted)
    ), compared AS MATERIALIZED (
        SELECT CASE WHEN c.prior IS NULL THEN 'new'
               WHEN c.prior=sha256(convert_to(jsonb_build_array(t,v,c.slot,c.ref,c.seat,
                    to_jsonb(c)-ARRAY['slot','ref','seat','prior','details'],c.details,
                    club.dispute_evidence(t,v,c.kind,c.entry_key,c.item_key))::text,'UTF8'))
               THEN 'closed' ELSE 'reopened' END AS status FROM cases c
    ), decisions AS (
        SELECT count(*),count(*) FILTER (WHERE status='new'),count(*) FILTER (WHERE status='reopened'),
               count(*) FILTER (WHERE status='closed') FROM compared
    )
    SELECT r.reason,r.bookings,r.seats,d.*,s.*
    FROM reasons r LEFT JOIN cash d ON r.reason IS NULL
    LEFT JOIN decisions s ON r.reason IS NULL AND EXISTS(SELECT FROM permitted)
    WHERE EXISTS(SELECT FROM access)
    ORDER BY r.reason NULLS FIRST
$$;
ALTER FUNCTION club.owner_decision_review(int,int,timestamptz,timestamptz) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.owner_decision_review(int,int,timestamptz,timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.owner_decision_review(int,int,timestamptz,timestamptz) TO club_runtime;
