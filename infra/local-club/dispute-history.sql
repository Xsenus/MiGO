-- Maintenance only on the private, stopped LocalClub copy. Do not use current
-- permissions or current payment evidence to invalidate historical decisions.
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

WITH staff AS NOT MATERIALIZED (
    SELECT s.tenant_id,s.account_id,s.session_id,a.venue,a.actor,a.staff_id,
           greatest(s.starts_at,h.starts_at,m.admitted_at) AS since,
           least(s.expires_at,h.expires_at,s.revoked_at,h.revoked_at,m.revoked_at) AS until
    FROM migo_session_store.verified_session s
    JOIN migo_session_store.membership_admission m USING(tenant_id,account_id,admission_id)
    JOIN migo_d2_scope.venue_admission v USING(tenant_id,account_id,admission_id)
    JOIN club.d2_site p ON (p.tenant_id,p.venue_id)=(v.tenant_id,v.venue_id)
    JOIN club.d2_account a ON (a.tenant,a.venue,a.account_id)=(p.tenant,p.venue,s.account_id)
    JOIN club.tariff_session h ON (h.session_id,h.tenant,h.venue,h.actor,h.staff_id)=
                                 (s.handle,a.tenant,a.venue,a.actor,a.staff_id)
    WHERE a.tenant=1 AND a.staff_id>0 AND (a.actor='finance' OR (a.actor='owner' AND h.may_edit))
), rules AS (
    -- Revision zero is the implicit owner-only policy before the first change.
    SELECT 0 AS revision,false AS finance,'-infinity'::timestamptz AS changed_at,true AS authorized
    UNION ALL
    SELECT p.revision,p.finance,p.changed_at,
           (s.actor='owner' AND p.changed_at>=s.since AND p.changed_at<s.until) IS TRUE
    FROM club.dispute_policy p LEFT JOIN staff s USING(tenant_id,account_id,session_id)
    WHERE p.tenant=1
), policy AS MATERIALIZED (
    SELECT revision,finance,changed_at,lead(changed_at) OVER w AS next_change,
           authorized AND revision=row_number() OVER w - 1
           AND (revision=0 OR (changed_at>=lag(changed_at) OVER w AND finance<>lag(finance) OVER w)) AS valid
    FROM rules WINDOW w AS (ORDER BY revision)
), journal AS MATERIALIZED (
    SELECT tenant_id,venue,entry_ref,seat,sequence,recorded_at,rule,actor,staff_id,account_id,session_id,
           row_number() OVER w AS expected,lag(recorded_at) OVER w AS previous_time,
           lag(rule) OVER w AS previous_rule
    FROM club.dispute_decision d WHERE d.tenant=1 AND d.venue=1
    WINDOW w AS (PARTITION BY entry_ref,seat ORDER BY sequence)
), records AS (
    SELECT entry_ref,seat,bool_or(sequence<>expected OR recorded_at<previous_time OR rule<previous_rule
                                  OR NOT isfinite(recorded_at)) IS TRUE AS broken
    FROM journal GROUP BY entry_ref,seat
), entries AS MATERIALIZED (
    SELECT e.number,e.customer,e.id,count(*) OVER (PARTITION BY e.number) AS copies
    FROM club.entry e WHERE e.tenant=1 AND e.venue=1
      AND EXISTS(SELECT FROM records r WHERE r.entry_ref=e.number)
), games AS MATERIALIZED (
    SELECT e.number,g.id,g.roster FROM entries e JOIN club.game g ON g.id=e.id
    WHERE g.tenant=1 AND g.venue=1 AND e.customer='openplay' AND e.copies=1
), places AS (
    -- The public ordinal includes removed seats and entries missing from one
    -- source. Use the same three sources as seat_review_rows, once per game.
    SELECT g.id,(s.item->>'Id')::uuid AS seat_id FROM games g
    CROSS JOIN LATERAL jsonb_array_elements(g.roster->'Seats') s(item)
    UNION
    SELECT g.id,l.seat_id FROM games g JOIN club.play_log l ON l.game_id=g.id
    WHERE l.tenant=1 AND l.venue=1 AND l.seat_id IS NOT NULL
    UNION
    SELECT g.id,f.seat_id FROM games g JOIN club.game_refund f ON f.game_id=g.id
    WHERE f.tenant=1 AND f.venue=1
), targets AS (
    SELECT e.number,0::bigint AS seats FROM entries e
    WHERE e.customer IN ('player','guest') AND e.copies=1
    UNION ALL
    SELECT g.number,count(p.seat_id) FROM games g JOIN places p USING(id)
    GROUP BY g.number HAVING count(p.seat_id)>0
), checked AS (
    SELECT CASE
        WHEN r.broken THEN 'history'
        WHEN t.number IS NULL OR (d.seat=0)<>(t.seats=0) OR d.seat>t.seats THEN 'target'
        WHEN (s.venue=d.venue AND s.actor=d.actor AND s.staff_id=d.staff_id
              AND d.recorded_at>=s.since AND d.recorded_at<s.until) IS NOT TRUE THEN 'author'
        WHEN (p.valid AND d.recorded_at>=p.changed_at AND (p.next_change IS NULL OR d.recorded_at<=p.next_change)
              AND (d.actor='owner' OR (d.actor='finance' AND p.finance))) IS NOT TRUE THEN 'permission'
        ELSE d.actor END AS result
    FROM journal d JOIN records r USING(entry_ref,seat)
    LEFT JOIN targets t ON d.entry_ref=t.number
    LEFT JOIN staff s USING(tenant_id,account_id,session_id)
    LEFT JOIN policy p ON p.revision=d.rule
)
SELECT concat_ws('|',
    (SELECT count(*) FROM policy WHERE revision>0),
    (SELECT count(*) FROM policy WHERE NOT valid),
    (SELECT count(*) FROM records WHERE seat=0),
    (SELECT count(*) FROM records WHERE seat>0),
    (SELECT count(*) FROM journal),
    count(*) FILTER (WHERE result='owner'),count(*) FILTER (WHERE result='finance'),
    count(*) FILTER (WHERE result='history'),count(*) FILTER (WHERE result='target'),
    count(*) FILTER (WHERE result='author'),count(*) FILTER (WHERE result='permission')) AS migo_dispute_totals
FROM checked;
COMMIT;
SELECT 'ok' AS migo_dispute_complete;
