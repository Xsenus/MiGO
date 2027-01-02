-- LocalClub only. Resolve the public row under the report role on every read.
-- The web role cannot query order keys, event identifiers or provider details.
CREATE FUNCTION club.order_issue_page(t int,v int,k text,entry_key uuid,item_key uuid,
                                      boundary timestamptz,marker bytea)
RETURNS TABLE(codes text[],moments timestamptz[],continuation bytea)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
DECLARE
    payment uuid;
    edge uuid;
    edge_reason text;
    -- The first request rechecks the ten visible events and reads the next ten.
    page_size int := CASE WHEN boundary IS NULL THEN 20 ELSE 10 END;
BEGIN
    IF club.scoped(t,v) IS NOT TRUE OR (boundary IS NULL)<>(marker IS NULL) THEN RETURN; END IF;
    SELECT o.id INTO payment FROM club.payment_order o
    WHERE (o.tenant,o.venue,o.kind,o.entry_id,o.item_id)=(t,v,k,entry_key,item_key);
    IF NOT FOUND THEN RETURN; END IF;

    -- The timestamp selects an indexed group, the opaque marker identifies
    -- an exact member even when one event generated several different issues.
    IF boundary IS NOT NULL THEN
        SELECT p.event_id,p.reason INTO edge,edge_reason FROM club.payment_issue p
        WHERE (p.tenant,p.venue,p.order_id,p.recorded_at)=(t,v,payment,boundary)
          AND sha256(int4send(t)||int4send(v)||uuid_send(payment)||uuid_send(p.event_id)||
                     convert_to(p.reason,'UTF8'))=marker;
        IF NOT FOUND THEN RETURN; END IF;
    END IF;

    RETURN QUERY
    WITH batch AS MATERIALIZED (
        SELECT p.reason,p.recorded_at,p.event_id FROM club.payment_issue p
        WHERE (p.tenant,p.venue,p.order_id)=(t,v,payment)
          AND p.recorded_at<=coalesce(boundary,'infinity'::timestamptz)
          AND (boundary IS NULL OR p.recorded_at<boundary OR (p.event_id,p.reason)>(edge,edge_reason))
        ORDER BY p.recorded_at DESC,p.event_id,p.reason LIMIT page_size+1
    ), ranked AS (
        SELECT b.*,row_number() OVER (ORDER BY b.recorded_at DESC,b.event_id,b.reason) n FROM batch b
    )
    SELECT array_agg(r.reason ORDER BY n),array_agg(r.recorded_at ORDER BY n),
           CASE WHEN count(*)>page_size THEN sha256(int4send(t)||int4send(v)||uuid_send(payment)||
              uuid_send((array_agg(r.event_id ORDER BY n))[page_size])||
              convert_to((array_agg(r.reason ORDER BY n))[page_size],'UTF8')) END
    FROM ranked r HAVING count(*)>0;
END $$;
ALTER FUNCTION club.order_issue_page(int,int,text,uuid,uuid,timestamptz,bytea) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.order_issue_page(int,int,text,uuid,uuid,timestamptz,bytea) FROM PUBLIC,club_runtime;
GRANT EXECUTE ON FUNCTION club.order_issue_page(int,int,text,uuid,uuid,timestamptz,bytea) TO club_reports;

CREATE FUNCTION club.finance_issue_page(t int,v int,game_slot timestamptz,entry_ref bigint,seat bigint,
                                        boundary timestamptz,marker bytea)
RETURNS TABLE(codes text[],moments timestamptz[],continuation bytea)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    WITH selected AS MATERIALIZED (
        SELECT 'booking' AS kind,b.entry_key,b.entry_key AS item_key
        FROM club.booking_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref-1) b
        WHERE seat=0 AND b.slot=game_slot AND b.ref=entry_ref AND NOT b.matched
        UNION ALL
        SELECT 'seat',s.entry_key,s.item_key
        FROM club.seat_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref,seat-1) s
        WHERE seat>0 AND s.slot=game_slot AND s.ref=entry_ref AND s.seat_no=seat AND NOT s.matched
    )
    SELECT issues.* FROM selected r
    CROSS JOIN LATERAL club.order_issue_page(t,v,r.kind,r.entry_key,r.item_key,boundary,marker) issues
    WHERE club.actor()='finance' AND club.allowed(t,v) AND entry_ref>0 AND seat>=0
$$;
ALTER FUNCTION club.finance_issue_page(int,int,timestamptz,bigint,bigint,timestamptz,bytea) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.finance_issue_page(int,int,timestamptz,bigint,bigint,timestamptz,bytea) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.finance_issue_page(int,int,timestamptz,bigint,bigint,timestamptz,bytea) TO club_runtime;
