-- Single-order evidence for the finance detail. No request, order or event keys in the API.
CREATE FUNCTION club.order_refunds(t int,v int,k text,entry_key uuid,item_key uuid)
RETURNS TABLE(verdict text,sale bigint,reserved bigint,returned bigint,pending bigint,unknown_count bigint,
              confirmed bigint,declined bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT CASE
        WHEN o.held<>parts.reserved OR o.returned<>parts.settled THEN 'balance'
        WHEN club.refund_ledger_ok(t,v,o.id,NULL) IS NOT TRUE THEN 'events'
        WHEN o.state<>'confirmed' OR o.disputed
             OR EXISTS (SELECT FROM club.payment_issue x WHERE (x.tenant,x.venue,x.order_id)=(t,v,o.id))
             OR NOT EXISTS (SELECT FROM club.payment_event e WHERE (e.tenant,e.venue,e.order_id)=(t,v,o.id)
                 AND e.decision='applied' AND e.outcome='confirmed'
                 AND (e.provider,e.environment,e.merchant,e.provider_payment,e.amount,e.currency)=
                     (o.provider,o.environment,o.merchant,o.provider_payment,o.amount,o.currency))
             THEN 'payment' ELSE 'verified' END,
        o.amount,o.held,o.returned,parts.pending,parts.unknown_count,parts.confirmed,parts.declined
    FROM club.payment_order o
    CROSS JOIN LATERAL (
        SELECT count(*) FILTER (WHERE r.state='pending') AS pending,
               count(*) FILTER (WHERE r.state='unknown') AS unknown_count,
               count(*) FILTER (WHERE r.state='confirmed') AS confirmed,
               count(*) FILTER (WHERE r.state='declined') AS declined,
               coalesce(sum(r.amount) FILTER (WHERE r.state IN ('pending','unknown')),0) AS reserved,
               coalesce(sum(r.amount) FILTER (WHERE r.state='confirmed'),0) AS settled
        FROM club.refund_part r WHERE (r.tenant,r.venue,r.order_id)=(t,v,o.id)
    ) parts
    WHERE club.scoped(t,v) AND (o.tenant,o.venue,o.kind,o.entry_id,o.item_id)=(t,v,k,entry_key,item_key)
$$;
ALTER FUNCTION club.order_refunds(int,int,text,uuid,uuid) OWNER TO club_payments;
REVOKE ALL ON FUNCTION club.order_refunds(int,int,text,uuid,uuid) FROM PUBLIC,club_runtime;
GRANT EXECUTE ON FUNCTION club.order_refunds(int,int,text,uuid,uuid) TO club_reports;

CREATE FUNCTION club.finance_refunds(t int,v int,game_slot timestamptz,entry_ref bigint,seat bigint)
RETURNS TABLE(verdict text,reserved bigint,returned bigint,pending bigint,unknown_count bigint,confirmed bigint,declined bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    WITH selected AS MATERIALIZED (
        SELECT 'booking' AS kind,b.entry_key,b.entry_key AS item_key,b.amount,b.payment_state,b.reason
        FROM club.booking_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref-1) b
        WHERE seat=0 AND b.slot=game_slot AND b.ref=entry_ref
        UNION ALL
        SELECT 'seat',s.entry_key,s.item_key,s.amount,s.payment_state,s.reason
        FROM club.seat_review_rows(t,v,game_slot,game_slot+interval '1 hour',entry_ref,seat-1) s
        WHERE seat>0 AND s.slot=game_slot AND s.ref=entry_ref AND s.seat_no=seat
    ), checked AS (
        SELECT CASE WHEN r.reason IS NULL AND (r.payment_state='unpaid' OR r.amount=0) THEN 'none'
                    WHEN r.reason NOT IN ('payment_evidence','refund_balance')
                      OR p.sale IS DISTINCT FROM r.amount THEN 'payment'
                    ELSE coalesce(p.verdict,'payment') END AS result,p.*
        FROM selected r LEFT JOIN LATERAL club.order_refunds(t,v,r.kind,r.entry_key,r.item_key) p ON true
        WHERE club.actor()='finance' AND club.allowed(t,v) AND entry_ref>0 AND seat>=0
    )
    SELECT result,CASE WHEN result='verified' THEN reserved END,CASE WHEN result='verified' THEN returned END,
           CASE WHEN result='verified' THEN pending END,CASE WHEN result='verified' THEN unknown_count END,
           CASE WHEN result='verified' THEN confirmed END,CASE WHEN result='verified' THEN declined END
    FROM checked
$$;
ALTER FUNCTION club.finance_refunds(int,int,timestamptz,bigint,bigint) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.finance_refunds(int,int,timestamptz,bigint,bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.finance_refunds(int,int,timestamptz,bigint,bigint) TO club_runtime;
