-- LocalClub only. Limit financial rows before reading their documents.
-- A disputed observation takes precedence over its individual status.
CREATE FUNCTION club.finance_cash_page(t int,v int,first_slot timestamptz,until_slot timestamptz,
                                       after_ref bigint,after_seat bigint)
RETURNS TABLE(ref bigint,slot timestamptz,amount bigint,state text,payment_state text,
              matched boolean,provider text,seat_no bigint,sale bigint,refunds bigint,
              verified_sale bigint,verified_refunds bigint,confirmed bigint,pending bigint,
              unknown_count bigint,declined bigint,flagged bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH page AS MATERIALIZED (
        SELECT r.* FROM (
            SELECT b.ref,b.slot,b.amount,b.state,b.payment_state,b.matched,b.provider,NULL::bigint AS seat_no,
                   'booking' AS kind,b.entry_key,b.entry_key AS item_key
            FROM club.booking_review_rows(t,v,first_slot,until_slot,after_ref) b
            UNION ALL
            SELECT s.ref,s.slot,s.amount,s.state,s.payment_state,s.matched,s.provider,s.seat_no,
                   'seat',s.entry_key,s.item_key
            FROM club.seat_review_rows(t,v,first_slot,until_slot,after_ref,after_seat) s
        ) r
        WHERE club.actor()='finance' AND club.allowed(t,v) AND after_ref>=0 AND after_seat>=0
        ORDER BY r.slot,r.ref,r.seat_no LIMIT 501
    )
    SELECT p.ref,p.slot,p.amount,p.state,p.payment_state,p.matched,p.provider,p.seat_no,c.*
    FROM page p CROSS JOIN LATERAL (
        SELECT coalesce(sum(d.amount) FILTER (WHERE d.operation='sale'),0)::bigint,
               coalesce(sum(d.amount) FILTER (WHERE d.operation='refund'),0)::bigint,
               coalesce(sum(d.amount) FILTER (WHERE d.operation='sale' AND d.status='confirmed' AND d.reason IS NULL),0)::bigint,
               coalesce(sum(d.amount) FILTER (WHERE d.operation='refund' AND d.status='confirmed' AND d.reason IS NULL),0)::bigint,
               count(*) FILTER (WHERE d.status='confirmed' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.status='pending' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.status='unknown' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.status='declined' AND d.reason IS NULL),
               count(*) FILTER (WHERE d.reason IS NOT NULL)
        FROM club.order_cash(t,v,p.kind,p.entry_key,p.item_key) d
    ) c
    ORDER BY p.slot,p.ref,p.seat_no
$$;
ALTER FUNCTION club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint) TO club_runtime;
