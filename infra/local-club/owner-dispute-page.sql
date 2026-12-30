-- Dispute desk only. Never return prices, identities, order IDs, documents,
-- evidence or decision authors. A close still requires a fresh dispute_snapshot.
CREATE FUNCTION club.owner_dispute_page(t int,v int,policy_version int,first_slot timestamptz,until_slot timestamptz,
                                        after_slot timestamptz,after_ref bigint,after_seat bigint,subset text)
RETURNS TABLE(slot timestamptz,ref bigint,seat bigint,reason text,status text)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp SET timezone = 'UTC' AS $$
    WITH admitted AS MATERIALIZED (
        SELECT 1 FROM club.dispute_rights(t,v) r WHERE r.permitted AND r.revision=policy_version
          AND club.actor()='owner' AND subset IN ('waiting','new','reopened','closed')
          AND isfinite(first_slot) AND isfinite(until_slot)
          AND (first_slot AT TIME ZONE 'Asia/Novosibirsk')::time=time '00:00'
          AND until_slot-first_slot IN (interval '24 hours',interval '168 hours')
          AND after_slot>=first_slot AND after_slot<until_slot AND after_ref>=0 AND after_seat>=0
    ), checked AS (
        SELECT b.ref,b.slot,0::bigint AS seat,'booking' AS kind,b.entry_key,b.entry_key AS item_key,
               b.amount,b.state,b.payment_state,b.provider,b.reason
        FROM club.booking_review_rows(t,v,after_slot,until_slot,after_ref,true) b
        WHERE EXISTS(SELECT FROM admitted)
        UNION ALL
        SELECT s.ref,s.slot,s.seat_no,'seat',s.entry_key,s.item_key,s.amount,s.state,s.payment_state,s.provider,s.reason
        FROM club.seat_review_rows(t,v,after_slot,until_slot,after_ref,after_seat,true) s
        WHERE EXISTS(SELECT FROM admitted)
    ), cases AS MATERIALIZED (
        SELECT c.*,d.details,club.last_dispute(t,v,c.ref,c.seat) AS prior
        FROM checked c LEFT JOIN LATERAL (
            SELECT count(doc.reason) AS flagged,jsonb_agg(to_jsonb(doc) ORDER BY doc.ordinal) AS details
            FROM club.order_cash(t,v,c.kind,c.entry_key,c.item_key) doc
            WHERE EXISTS(SELECT FROM club.payment_evidence p
                WHERE (p.tenant,p.venue,p.kind,p.entry_id,p.item_id)=(t,v,c.kind,c.entry_key,c.item_key))
        ) d ON true
        WHERE c.reason IS NOT NULL OR d.flagged>0
    ), compared AS (
        SELECT c.slot,c.ref,c.seat,coalesce(c.reason,'receipt') AS reason,
            CASE WHEN c.prior IS NULL THEN 'new'
                 WHEN c.prior=sha256(convert_to(jsonb_build_array(t,v,c.slot,c.ref,c.seat,
                    to_jsonb(c)-ARRAY['slot','ref','seat','prior','details'],c.details,
                    club.dispute_evidence(t,v,c.kind,c.entry_key,c.item_key))::text,'UTF8'))
                 THEN 'closed' ELSE 'reopened' END AS status FROM cases c
    )
    SELECT p.slot,p.ref,p.seat,p.reason,p.status FROM compared p
    WHERE CASE WHEN subset='waiting' THEN p.status IN ('new','reopened') ELSE p.status=subset END
    ORDER BY p.slot,p.ref,p.seat LIMIT 11
$$;
ALTER FUNCTION club.owner_dispute_page(int,int,int,timestamptz,timestamptz,timestamptz,bigint,bigint,text) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.owner_dispute_page(int,int,int,timestamptz,timestamptz,timestamptz,bigint,bigint,text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.owner_dispute_page(int,int,int,timestamptz,timestamptz,timestamptz,bigint,bigint,text) TO club_runtime;
