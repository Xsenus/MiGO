-- LocalClub only. Count records and documents separately in one snapshot.
-- Only the grand total carries receipt counts. Never return payment amounts,
-- document references or a link between a receipt and a particular reason.
CREATE FUNCTION club.owner_cash_review(t int,v int,first_slot timestamptz,until_slot timestamptz)
RETURNS TABLE(reason text,bookings int,seats int,documents bigint,confirmed bigint,pending bigint,
              unknown_count bigint,declined bigint,flagged bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH access AS MATERIALIZED (
        SELECT 1 WHERE club.actor()='owner' AND club.allowed(t,v)
          AND isfinite(first_slot) AND isfinite(until_slot)
          AND (first_slot AT TIME ZONE 'Asia/Novosibirsk')::time=time '00:00'
          AND until_slot-first_slot IN (interval '24 hours',interval '168 hours')
    ), checked AS MATERIALIZED (
        SELECT b.reason,'booking' AS kind,b.entry_key,b.entry_key AS item_key
        FROM club.booking_review_rows(t,v,first_slot,until_slot,0,true) b
        WHERE EXISTS (SELECT FROM access)
        UNION ALL
        SELECT s.reason,'seat',s.entry_key,s.item_key
        FROM club.seat_review_rows(t,v,first_slot,until_slot,0,0,true) s
        WHERE EXISTS (SELECT FROM access)
    ), records AS (
        SELECT c.reason,count(*) FILTER (WHERE c.kind='booking')::int AS bookings,
               count(*) FILTER (WHERE c.kind='seat')::int AS seats
        FROM checked c
        GROUP BY GROUPING SETS ((c.reason),())
        HAVING GROUPING(c.reason)=1 OR c.reason IS NOT NULL
    ), orders AS MATERIALIZED (
        -- This view contains a row for every order, even without an applied
        -- event. Require the scoped key only. Filtering on verified would
        -- suppress disputed sales and partial returns.
        SELECT c.kind,c.entry_key,c.item_key FROM checked c
        WHERE EXISTS (SELECT FROM club.payment_evidence p
                      WHERE (p.tenant,p.venue,p.kind,p.entry_id,p.item_id)=(t,v,c.kind,c.entry_key,c.item_key))
    ), receipts AS (
        SELECT count(*),count(*) FILTER (WHERE d.status='confirmed' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.status='pending' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.status='unknown' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.status='declined' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.reason IS NOT NULL)
        FROM orders c CROSS JOIN LATERAL club.order_cash(t,v,c.kind,c.entry_key,c.item_key) d
    )
    SELECT r.reason,r.bookings,r.seats,d.*
    FROM records r LEFT JOIN receipts d ON r.reason IS NULL
    WHERE EXISTS (SELECT FROM access)
    ORDER BY r.reason NULLS FIRST
$$;
ALTER FUNCTION club.owner_cash_review(int,int,timestamptz,timestamptz) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.owner_cash_review(int,int,timestamptz,timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.owner_cash_review(int,int,timestamptz,timestamptz) TO club_runtime;
