-- Fresh LocalClub only. Seek by the same public key used to order JSON and CSV.
-- The two private projections number seats before seeking, including missing roster entries.
CREATE FUNCTION club.finance_page(t int,v int,first_slot timestamptz,until_slot timestamptz,
                                  after_ref bigint,after_seat bigint,details boolean)
RETURNS TABLE(ref bigint,slot timestamptz,amount bigint,state text,payment_state text,
              matched boolean,provider text,seat_no bigint,reason text,codes text[],moments timestamptz[])
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH page AS MATERIALIZED (
        SELECT r.* FROM (
            SELECT b.ref,b.slot,b.amount,b.state,b.payment_state,b.matched,b.provider,NULL::bigint AS seat_no,
                   b.reason,'booking' AS kind,b.entry_key,b.entry_key AS item_key
            FROM club.booking_review_rows(t,v,first_slot,until_slot,after_ref) b
            UNION ALL
            SELECT s.ref,s.slot,s.amount,s.state,s.payment_state,s.matched,s.provider,s.seat_no,
                   s.reason,'seat',s.entry_key,s.item_key
            FROM club.seat_review_rows(t,v,first_slot,until_slot,after_ref,after_seat) s
        ) r
        WHERE club.actor()='finance' AND club.allowed(t,v) AND after_ref>=0 AND after_seat>=0
        ORDER BY r.slot,r.ref,r.seat_no LIMIT 501
    ), problems AS MATERIALIZED (
        SELECT p.* FROM page p WHERE details AND NOT p.matched
    )
    SELECT p.ref,p.slot,p.amount,p.state,p.payment_state,p.matched,p.provider,p.seat_no,p.reason,i.codes,i.moments
    FROM problems p CROSS JOIN LATERAL club.order_issues(t,v,p.kind,p.entry_key,p.item_key) i
    UNION ALL
    SELECT p.ref,p.slot,p.amount,p.state,p.payment_state,p.matched,p.provider,p.seat_no,p.reason,NULL,NULL
    FROM page p WHERE NOT details OR p.matched
    ORDER BY 2,1,8
$$;
ALTER FUNCTION club.finance_page(int,int,timestamptz,timestamptz,bigint,bigint,boolean) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.finance_page(int,int,timestamptz,timestamptz,bigint,bigint,boolean) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.finance_page(int,int,timestamptz,timestamptz,bigint,bigint,boolean) TO club_runtime;
