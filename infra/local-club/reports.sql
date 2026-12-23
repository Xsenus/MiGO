-- LocalClub only. Neither reporting profile can read raw entries, snapshots or receipts.
CREATE ROLE club_reports NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_reports;
GRANT EXECUTE ON FUNCTION club.scoped(int,int), club.allowed(int,int), club.actor() TO club_reports;
GRANT SELECT ON club.access TO club_reports;
GRANT SELECT(tenant,venue,id,number,customer,starts,court,price,status,payment,version,provider) ON club.entry TO club_reports;
GRANT EXECUTE ON FUNCTION club.no_charge(int,int,uuid) TO club_reports;
GRANT EXECUTE ON FUNCTION club.payment_verified(int,int,text,uuid,uuid,text,uuid,int,text,bigint,boolean,boolean) TO club_reports;
GRANT SELECT(tenant,venue,entry_id,actor,request_id,version,action,snapshot) ON club.receipt TO club_reports;
GRANT SELECT ON club.refund_ack TO club_reports;
CREATE POLICY report_ack ON club.refund_ack FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor()='finance');
CREATE POLICY report_entry ON club.entry FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','finance'));
CREATE POLICY report_event ON club.receipt FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor()='finance');

CREATE FUNCTION club.court_hours(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(play_date date, court_no int, booked int, attended int, maintenance int, cancelled int)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT (starts AT TIME ZONE 'Asia/Novosibirsk')::date, court,
        count(*) FILTER (WHERE status IN ('confirmed','attended'))::int,
        count(*) FILTER (WHERE status='attended')::int,
        count(*) FILTER (WHERE status='maintenance')::int,
        count(*) FILTER (WHERE status='cancelled' AND customer<>'admin')::int
    FROM club.entry
    WHERE club.actor()='owner' AND tenant=t AND venue=v AND starts >= first_slot AND starts < until_slot
        AND until_slot <= first_slot + interval '168 hours'
    GROUP BY 1,2
$$;

-- Compare actual state against the receipt of the latest transition and the payment event.
-- A receipt is internal command evidence. It is never a fiscal receipt.
CREATE FUNCTION club.reconciliation(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(ref bigint, slot timestamptz, amount bigint, state text, payment_state text, matched boolean, provider text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT e.number, e.starts, e.price, e.status,
        CASE WHEN e.payment='requested' AND e.status='cancelled' AND ack.version=e.version
            AND ack.customer=e.customer AND ack.amount=e.price AND ack.currency='RUB' AND ack.provider=e.provider
            THEN 'refunded' ELSE e.payment END,
        coalesce(latest.snapshot @> jsonb_build_object(
                'tenant',t,'venue',v,'id',e.id,'number',e.number,'price',e.price,'currency','RUB',
                'version',e.version,'status',e.status,'payment',e.payment,'provider',e.provider)
            AND CASE e.status
                WHEN 'cancelled' THEN latest.action='cancel' AND e.payment IN ('unpaid','review','requested')
                WHEN 'attended' THEN latest.action='attend' AND e.payment IN ('unpaid','paid')
                WHEN 'confirmed' THEN (latest.action='book' AND e.payment='unpaid' AND e.version=1)
                    OR (latest.action='move' AND e.payment IN ('unpaid','paid'))
                    OR (latest.action='pay' AND e.payment='paid')
                ELSE false END
            AND (ack.entry_id IS NULL OR (e.payment='requested' AND e.status='cancelled'
                AND ack.customer=e.customer AND ack.version=e.version AND ack.amount=e.price AND ack.currency='RUB' AND ack.provider=e.provider))
            AND history.events=e.version AND history.first_version=1 AND history.last_version=e.version
            AND CASE WHEN e.payment='unpaid' THEN history.payments=0 AND club.no_charge(t,v,e.id)
                ELSE history.payments=1 AND history.valid_payments=1 END, false), e.provider
    FROM club.entry e
    LEFT JOIN club.refund_ack ack ON (ack.tenant,ack.venue,ack.entry_id)=(e.tenant,e.venue,e.id)
    LEFT JOIN club.receipt latest ON (latest.tenant,latest.venue,latest.entry_id,latest.version)
                                  = (e.tenant,e.venue,e.id,e.version)
    CROSS JOIN LATERAL (
        SELECT count(*) AS events, min(r.version) AS first_version, max(r.version) AS last_version,
            count(*) FILTER (WHERE r.action='pay') AS payments,
            count(*) FILTER (WHERE r.action='pay' AND r.actor=e.customer
                AND club.payment_verified(t,v,'booking',e.id,e.id,r.actor,r.request_id,r.version,e.provider,e.price,false,ack.entry_id IS NOT NULL)
                AND r.snapshot @> jsonb_build_object(
                'id',e.id,'version',r.version,'currency','RUB','price',e.price,
                'status','confirmed','payment','paid','provider',e.provider)) AS valid_payments
        FROM club.receipt r
        WHERE (r.tenant,r.venue,r.entry_id)=(e.tenant,e.venue,e.id)
    ) history
    WHERE club.actor()='finance' AND e.tenant=t AND e.venue=v AND e.customer NOT IN ('admin','openplay')
        AND e.starts >= first_slot AND e.starts < until_slot AND until_slot <= first_slot + interval '168 hours'
    ORDER BY e.starts,e.id LIMIT 501
$$;
ALTER FUNCTION club.court_hours(int,int,timestamptz,timestamptz) OWNER TO club_reports;
ALTER FUNCTION club.reconciliation(int,int,timestamptz,timestamptz) OWNER TO club_reports;
GRANT EXECUTE ON FUNCTION club.court_hours(int,int,timestamptz,timestamptz),
    club.reconciliation(int,int,timestamptz,timestamptz) TO club_runtime;
