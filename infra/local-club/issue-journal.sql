-- LocalClub only. Only club_reports may resolve an internal booking or seat
-- key. Keep provider data, amounts, request and event IDs inside club_payments.
CREATE INDEX payment_issue_recent ON club.payment_issue
    (tenant, venue, order_id, recorded_at DESC, event_id, reason);

CREATE FUNCTION club.order_issues(t int, v int, k text, entry_key uuid, item_key uuid)
RETURNS TABLE(codes text[], moments timestamptz[])
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    -- The eleventh event is a sentinel for the ten displayed entries.
    SELECT array_agg(i.reason ORDER BY i.recorded_at DESC,i.event_id,i.reason),
           array_agg(i.recorded_at ORDER BY i.recorded_at DESC,i.event_id,i.reason)
    FROM club.payment_order o
    CROSS JOIN LATERAL (
        SELECT p.recorded_at,p.event_id,p.reason FROM club.payment_issue p
        WHERE (p.tenant,p.venue,p.order_id)=(t,v,o.id)
        ORDER BY p.recorded_at DESC,p.event_id,p.reason LIMIT 11
    ) i
    WHERE club.scoped(t,v) AND (o.tenant,o.venue,o.kind,o.entry_id,o.item_id)=(t,v,k,entry_key,item_key)
$$;
ALTER FUNCTION club.order_issues(int,int,text,uuid,uuid) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.order_issues(int,int,text,uuid,uuid) FROM PUBLIC,club_runtime;
GRANT EXECUTE ON FUNCTION club.order_issues(int,int,text,uuid,uuid) TO club_reports;

-- Return the same sorted page, including matches for the shared cap. The
-- historical seat reference is derived by seat_review_rows, never guessed
-- from the current roster or supplied by the caller.
CREATE FUNCTION club.finance_journal(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(ref bigint, slot timestamptz, state text, payment_state text,
              matched boolean, seat_no bigint, reason text, codes text[], moments timestamptz[])
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH page AS MATERIALIZED (
        SELECT r.* FROM (
            SELECT b.ref,b.slot,b.state,b.payment_state,b.matched,NULL::bigint AS seat_no,b.reason,
                   'booking' AS kind,b.entry_key,b.entry_key AS item_key
            FROM club.booking_review_rows(t,v,first_slot,until_slot) b
            UNION ALL
            SELECT s.ref,s.slot,s.state,s.payment_state,s.matched,s.seat_no,s.reason,
                   'seat',s.entry_key,s.item_key
            FROM club.seat_review_rows(t,v,first_slot,until_slot) s
        ) r
        WHERE club.actor()='finance' AND club.allowed(t,v)
        ORDER BY r.slot,r.ref,r.seat_no LIMIT 501
    ), problems AS MATERIALIZED (
        SELECT p.* FROM page p WHERE NOT p.matched AND (SELECT count(*) FROM page)<=500
    )
    SELECT p.ref,p.slot,p.state,p.payment_state,p.matched,p.seat_no,p.reason,i.codes,i.moments
    FROM problems p CROSS JOIN LATERAL club.order_issues(t,v,p.kind,p.entry_key,p.item_key) i
    UNION ALL
    SELECT p.ref,p.slot,p.state,p.payment_state,p.matched,p.seat_no,p.reason,NULL,NULL
    FROM page p WHERE p.matched OR (SELECT count(*) FROM page)>500
    ORDER BY 2,1,6
$$;
ALTER FUNCTION club.finance_journal(int,int,timestamptz,timestamptz) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.finance_journal(int,int,timestamptz,timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.finance_journal(int,int,timestamptz,timestamptz) TO club_runtime;
