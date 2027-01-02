-- One home site and one read-only snapshot, including on an earlier installation.
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog,pg_temp;
SET LOCAL statement_timeout = '15s';
SET LOCAL club.tenant = '1';
SET LOCAL club.venue = '1';
DO $verify$
BEGIN
    IF current_setting('server_version_num')::int / 10000 <> 18
       OR current_setting('transaction_read_only') <> 'on'
       OR NOT EXISTS (SELECT FROM club.installation WHERE singleton AND format=@format@ AND id='@installation@')
       OR NOT EXISTS (SELECT FROM club.access WHERE tenant=1 AND venue=1 AND actor='owner')
    THEN RAISE EXCEPTION 'Unsupported LocalClub source'; END IF;
END $verify$;

WITH items AS MATERIALIZED (
    SELECT r.order_id, count(*) AS parts,
           count(*) FILTER (WHERE r.state='pending') AS pending,
           count(*) FILTER (WHERE r.state='unknown') AS unknown_count,
           count(*) FILTER (WHERE r.state='confirmed') AS confirmed,
           count(*) FILTER (WHERE r.state='declined') AS declined,
           coalesce(sum(r.amount) FILTER (WHERE r.state IN ('pending','unknown')),0) AS reserved,
           coalesce(sum(r.amount) FILTER (WHERE r.state='confirmed'),0) AS settled
    FROM club.refund_part r WHERE (r.tenant,r.venue)=(1,1) GROUP BY r.order_id
), checks AS MATERIALIZED (
    SELECT p.amount,p.held,p.returned,i.parts,i.pending,i.unknown_count,i.confirmed,i.declined,
           CASE WHEN p.held<>coalesce(i.reserved,0) OR p.returned<>coalesce(i.settled,0) THEN 'balance'
                WHEN proof.matches IS NOT TRUE THEN 'events'
                WHEN p.state<>'confirmed' OR p.disputed
                  OR EXISTS (SELECT FROM club.payment_issue x WHERE (x.tenant,x.venue,x.order_id)=(1,1,p.id))
                  OR NOT EXISTS (SELECT FROM club.payment_event e WHERE (e.tenant,e.venue,e.order_id)=(1,1,p.id)
                      AND e.decision='applied' AND e.outcome='confirmed'
                      AND (e.provider,e.environment,e.merchant,e.provider_payment,e.amount,e.currency)=
                          (p.provider,p.environment,p.merchant,p.provider_payment,p.amount,p.currency))
                THEN 'payment' ELSE 'matched' END AS reason
    FROM club.payment_order p
    LEFT JOIN items i ON i.order_id=p.id
    CROSS JOIN LATERAL (SELECT 1 AS t,1 AS v,p.id AS p_order,NULL::uuid AS p_settling) args
    LEFT JOIN LATERAL (
-- include refund-ledger-check.sql
    ) proof(matches) ON true
    WHERE (p.tenant,p.venue)=(1,1) AND (i.parts IS NOT NULL OR p.held<>0 OR p.returned<>0)
)
SELECT concat_ws('|',count(*),count(*) FILTER (WHERE reason='matched'),count(*) FILTER (WHERE reason='balance'),
    count(*) FILTER (WHERE reason='events'),count(*) FILTER (WHERE reason='payment'),
    (SELECT count(*) FROM club.refund_part WHERE (tenant,venue)=(1,1)),
    coalesce(sum(pending),0),coalesce(sum(unknown_count),0),
    coalesce(sum(confirmed),0),coalesce(sum(declined),0),
    coalesce(sum(amount) FILTER (WHERE reason='matched'),0),
    coalesce(sum(held) FILTER (WHERE reason='matched'),0),
    coalesce(sum(returned) FILTER (WHERE reason='matched'),0),
    coalesce(sum(amount-held-returned) FILTER (WHERE reason='matched'),0)) AS migo_refund_totals
FROM checks;
COMMIT;
SELECT 'ok' AS migo_refund_complete;
