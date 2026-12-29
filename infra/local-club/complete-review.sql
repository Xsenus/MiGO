-- LocalClub only. Only a scoped owner may count the whole day or week.
-- No operation identifiers, timestamps or payment fields cross this boundary.
CREATE FUNCTION club.complete_review(t int,v int,first_slot timestamptz,until_slot timestamptz)
RETURNS TABLE(reason text,bookings int,seats int)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH access AS MATERIALIZED (
        SELECT 1 WHERE club.actor()='owner' AND club.allowed(t,v)
          AND isfinite(first_slot) AND isfinite(until_slot)
          AND (first_slot AT TIME ZONE 'Asia/Novosibirsk')::time=time '00:00'
          AND until_slot-first_slot IN (interval '24 hours',interval '168 hours')
    ), checked AS (
        SELECT b.reason,false AS seat
        FROM club.booking_review_rows(t,v,first_slot,until_slot,0,true) b
        WHERE EXISTS (SELECT FROM access)
        UNION ALL
        SELECT s.reason,true
        FROM club.seat_review_rows(t,v,first_slot,until_slot,0,0,true) s
        WHERE EXISTS (SELECT FROM access)
    )
    SELECT c.reason,count(*) FILTER (WHERE NOT c.seat)::int,count(*) FILTER (WHERE c.seat)::int
    FROM checked c
    GROUP BY GROUPING SETS ((c.reason),())
    HAVING (GROUPING(c.reason)=1 OR c.reason IS NOT NULL) AND EXISTS (SELECT FROM access)
    ORDER BY c.reason NULLS FIRST
$$;
ALTER FUNCTION club.complete_review(int,int,timestamptz,timestamptz) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.complete_review(int,int,timestamptz,timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.complete_review(int,int,timestamptz,timestamptz) TO club_runtime;
