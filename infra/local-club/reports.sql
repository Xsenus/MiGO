-- LocalClub only. Neither reporting profile can read raw entries, snapshots or receipts.
CREATE ROLE club_reports NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_reports;
GRANT EXECUTE ON FUNCTION club.scoped(int,int), club.allowed(int,int), club.actor() TO club_reports;
GRANT SELECT ON club.access TO club_reports;
GRANT SELECT(tenant,venue,id,number,customer,starts,court,price,status,payment,version,provider) ON club.entry TO club_reports;
GRANT SELECT ON club.payment_evidence TO club_reports;
GRANT SELECT(tenant,venue,entry_id,actor,request_id,version,action,snapshot) ON club.receipt TO club_reports;
GRANT SELECT ON club.refund_ack TO club_reports;
-- Resolve the current grant once per statement. The row check still requires the exact tenant and venue.
CREATE FUNCTION club.report_enabled() RETURNS boolean LANGUAGE sql STABLE SET search_path = pg_catalog, club AS $$
    SELECT EXISTS (SELECT FROM club.access a
        WHERE club.scoped(a.tenant,a.venue) AND a.actor=club.actor() AND club.allowed(a.tenant,a.venue))
$$;
ALTER FUNCTION club.report_enabled() OWNER TO club_reports;
CREATE POLICY report_ack ON club.refund_ack FOR SELECT TO club_reports
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','finance'));
CREATE POLICY report_entry ON club.entry FOR SELECT TO club_reports
    USING (club.scoped(tenant,venue) AND club.actor() IN ('owner','finance') AND (SELECT club.report_enabled()));
CREATE POLICY report_event ON club.receipt FOR SELECT TO club_reports
    USING (club.scoped(tenant,venue) AND club.actor() IN ('owner','finance') AND (SELECT club.report_enabled()));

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

-- Public references are the tie-breaker within a slot, shared by bookings and games.
CREATE UNIQUE INDEX entry_report_page ON club.entry(tenant,venue,starts,number);

-- Compare actual state against the receipt of the latest transition and the payment event.
-- A receipt is internal command evidence. It is never a fiscal receipt.
-- Private input for both reports. Only club_reports can execute it.
CREATE FUNCTION club.booking_review_rows(t int, v int, first_slot timestamptz, until_slot timestamptz, after_ref bigint DEFAULT 0, whole_period boolean DEFAULT false)
RETURNS TABLE(ref bigint, slot timestamptz, amount bigint, state text, payment_state text, matched boolean, provider text, reason text, entry_key uuid)
LANGUAGE sql STABLE SECURITY INVOKER SET search_path = pg_catalog, club AS $$
    -- Bound the page before touching receipts or orders. Scope checks stay inside the same statement.
    WITH entries AS MATERIALIZED (
        SELECT e.tenant,e.venue,e.id,e.number,e.customer,e.starts,e.price,e.status,e.payment,e.version,e.provider
        FROM club.entry e
        WHERE club.actor() IN ('owner','finance') AND e.tenant=t AND e.venue=v AND e.customer NOT IN ('admin','openplay')
          AND e.starts >= first_slot AND e.starts < until_slot AND until_slot <= first_slot + interval '168 hours'
          AND (e.starts,e.number) > (first_slot,after_ref)
        ORDER BY e.starts,e.number LIMIT CASE WHEN whole_period AND club.actor()='owner' THEN NULL ELSE 501 END
    )
    SELECT e.number, e.starts, e.price, e.status,
        CASE WHEN e.payment='requested' AND e.status='cancelled' AND ack.version=e.version
            AND ack.customer=e.customer AND ack.amount=e.price AND ack.currency='RUB' AND ack.provider=e.provider
            THEN 'refunded' ELSE e.payment END,
        diagnosis.reason IS NULL, e.provider, diagnosis.reason, e.id
    FROM entries e
    -- An aggregate without GROUP BY always yields one row, even when all receipts are missing.
    -- Keep it keyed: a materialized history joined by nested loop scanned the whole page per booking.
    CROSS JOIN LATERAL (
        SELECT count(*) AS events, min(r.version) AS first_version, max(r.version) AS last_version,
            max(r.action) FILTER (WHERE r.version=e.version) AS last_action,
            bool_or(r.snapshot @> jsonb_build_object(
                'tenant',t,'venue',v,'id',e.id,'number',e.number,'price',e.price,'currency','RUB',
                'customer',e.customer,'version',e.version,'status',e.status,'payment',e.payment,'provider',e.provider))
                FILTER (WHERE r.version=e.version) AS last_matches,
            count(*) FILTER (WHERE r.action='pay') AS payments,
            count(*) FILTER (WHERE r.action='pay' AND r.actor=e.customer
                AND r.snapshot @> jsonb_build_object(
                'tenant',t,'venue',v,'number',e.number,'customer',e.customer,
                'id',e.id,'version',r.version,'currency','RUB','price',e.price,
                'status','confirmed','payment','paid','provider',e.provider)
                -- The paid service is the immediately preceding book/move, even after a later transfer.
                AND EXISTS (
                    SELECT FROM club.receipt q
                    WHERE (q.tenant,q.venue,q.entry_id,q.version)=(t,v,e.id,r.version-1)
                      AND q.action=CASE WHEN q.version=1 THEN 'book' ELSE 'move' END
                      AND q.actor IN (e.customer,'admin')
                      AND q.snapshot @> jsonb_build_object('payment','unpaid','version',q.version)
                      AND q.snapshot->>'provider' IS NULL
                      AND (q.snapshot - ARRAY['version','provider','payment','pricing'])
                        = (r.snapshot - ARRAY['version','provider','payment'])
                      AND (NOT (q.snapshot ? 'pricing') OR (
                          q.snapshot->'pricing' @> jsonb_build_object(
                              'format',1,'tenant',t,'venue',v,'entry',e.id,'version',q.version,
                              'amounts',jsonb_build_object('currency','RUB','total',e.price))
                          AND q.snapshot @@ 'strict
                              $.pricing.tariffRevision > 0 &&
                              $.pricing.tariffRevision.floor() == $.pricing.tariffRevision &&
                              $.pricing.amounts.court >= 1 && $.pricing.amounts.court <= 100000000 &&
                              $.pricing.amounts.court.floor() == $.pricing.amounts.court &&
                              (($.coach == false && $.pricing.amounts.coach == null && $.pricing.amounts.court == $.price) ||
                               ($.coach == true && $.pricing.amounts.coach >= 0 && $.pricing.amounts.coach <= 100000000 &&
                                $.pricing.amounts.court + $.pricing.amounts.coach == $.price))')))) AS valid_payments,
            (array_agg(r.request_id) FILTER (WHERE r.action='pay'))[1] AS paid_request,
            max(r.version) FILTER (WHERE r.action='pay') AS paid_version
        FROM club.receipt r
        WHERE r.tenant=t AND r.venue=v AND r.entry_id=e.id
    ) history
    LEFT JOIN club.refund_ack ack ON (ack.tenant,ack.venue,ack.entry_id)=(e.tenant,e.venue,e.id)
    -- The order key is unique, as is the applied confirmation. Keep this lookup correlated
    -- through the security-barrier view even when RLS makes the page appear to have one row.
    LEFT JOIN LATERAL (
        SELECT p.customer,p.request_id,p.revision,p.provider,p.amount,p.returned,p.no_charge,p.verified,p.entry_id
        FROM club.payment_evidence p
        WHERE (p.tenant,p.venue,p.kind,p.entry_id,p.item_id)=(t,v,'booking',e.id,e.id)
        LIMIT 1
    ) o ON true
    -- One deterministic cause per row. Unknown evidence must not pass a check.
    CROSS JOIN LATERAL (
        SELECT CASE
            WHEN (history.events=e.version AND history.first_version=1 AND history.last_version=e.version)
                IS NOT TRUE THEN 'receipt_history'
            WHEN history.last_matches IS NOT TRUE THEN 'latest_receipt'
            WHEN (CASE e.status
                WHEN 'cancelled' THEN history.last_action='cancel' AND e.payment IN ('unpaid','review','requested')
                WHEN 'attended' THEN history.last_action='attend' AND e.payment IN ('unpaid','paid')
                WHEN 'confirmed' THEN (history.last_action='book' AND e.payment='unpaid' AND e.version=1)
                    OR (history.last_action='move' AND e.payment IN ('unpaid','paid'))
                    OR (history.last_action='pay' AND e.payment='paid')
                ELSE false END) IS NOT TRUE THEN 'transition'
            WHEN ack.entry_id IS NOT NULL AND (e.payment='requested' AND e.status='cancelled'
                AND ack.customer=e.customer AND ack.version=e.version AND ack.amount=e.price
                AND ack.currency='RUB' AND ack.provider=e.provider) IS NOT TRUE THEN 'refund_ack'
            WHEN e.payment='unpaid' THEN CASE
                WHEN (history.payments=0 AND (o.entry_id IS NULL OR o.no_charge)) IS NOT TRUE
                    THEN 'unexpected_charge' END
            WHEN history.payments<>1 OR history.valid_payments<>1 THEN 'payment_receipt'
            WHEN o.entry_id IS NULL THEN 'missing_order'
            WHEN ((o.customer,o.request_id,o.revision,o.provider,o.amount)=
                (e.customer,history.paid_request,history.paid_version,e.provider,e.price)) IS NOT TRUE THEN 'order_details'
            WHEN o.verified IS NOT TRUE THEN 'payment_evidence'
            WHEN (o.returned=CASE WHEN ack.entry_id IS NOT NULL THEN e.price ELSE 0 END) IS NOT TRUE
                THEN 'refund_balance'
        END AS reason
        OFFSET 0
    ) diagnosis
    ORDER BY e.starts,e.number
$$;
ALTER FUNCTION club.court_hours(int,int,timestamptz,timestamptz) OWNER TO club_reports;
ALTER FUNCTION club.booking_review_rows(int,int,timestamptz,timestamptz,bigint,boolean) OWNER TO club_reports;
REVOKE ALL ON FUNCTION club.booking_review_rows(int,int,timestamptz,timestamptz,bigint,boolean) FROM PUBLIC,club_runtime;

CREATE FUNCTION club.reconciliation(t int, v int, first_slot timestamptz, until_slot timestamptz)
RETURNS TABLE(ref bigint, slot timestamptz, amount bigint, state text, payment_state text, matched boolean, provider text, reason text)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT r.ref,r.slot,r.amount,r.state,r.payment_state,r.matched,r.provider,r.reason
    FROM club.booking_review_rows(t,v,first_slot,until_slot) r
    WHERE club.actor()='finance' AND club.allowed(t,v)
$$;
ALTER FUNCTION club.reconciliation(int,int,timestamptz,timestamptz) OWNER TO club_reports;
GRANT EXECUTE ON FUNCTION club.court_hours(int,int,timestamptz,timestamptz),
    club.reconciliation(int,int,timestamptz,timestamptz) TO club_runtime;
