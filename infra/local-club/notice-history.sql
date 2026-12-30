-- Offline maintenance on a disposable LocalClub copy. No worker or application grants.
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

-- Same fixed home site as ClubWorker. Include the last lease even before the next
-- Claim marks it dead. No inference about eligibility for another delivery.
WITH candidates AS MATERIALIZED (
    SELECT tenant,venue,id,recipient,kind,starts,court,created,expires,
           CASE WHEN attempts<>4 OR state='ready' THEN 'inconsistent'
                WHEN state='dead' THEN 'dead'
                WHEN available_at<=transaction_timestamp() THEN 'elapsed'
                ELSE 'active' END AS phase
    FROM club.outbox
    WHERE tenant=1 AND venue=1 AND (state='dead' OR (attempts=4 AND state IN ('leased','ready'))
                                    OR (attempts=0 AND state='leased'))
), evidence AS (
    SELECT q.phase,
           CASE WHEN i.id IS NULL THEN 'absent'
                WHEN (i.recipient,i.kind,i.starts,i.court,i.created,i.expires) IS DISTINCT FROM
                     (q.recipient,q.kind,q.starts,q.court,q.created,q.expires) THEN 'different'
                WHEN b.attempt IS NOT NULL AND coalesce(a.resolution,a.outcome) IS DISTINCT FROM 'failed'
                     THEN 'sequence'
                WHEN a.attempt IS NULL THEN 'unrouted'
                WHEN coalesce(b.resolution,b.outcome,a.resolution,a.outcome)='unknown' THEN 'unknown'
                WHEN coalesce(b.resolution,b.outcome,a.resolution,a.outcome)='delivered' THEN 'confirmed'
                WHEN coalesce(b.resolution,b.outcome,a.resolution,a.outcome)='skipped' THEN 'skipped'
                WHEN b.attempt IS NULL THEN 'first_failed'
                ELSE 'both_failed' END AS result
    FROM candidates q
    LEFT JOIN club.inbox i USING(tenant,venue,id)
    LEFT JOIN club.delivery a ON (a.tenant,a.venue,a.event_id,a.attempt)=(q.tenant,q.venue,q.id,1)
    LEFT JOIN club.delivery b ON (b.tenant,b.venue,b.event_id,b.attempt)=(q.tenant,q.venue,q.id,2)
), groups AS (
    SELECT phase,result,count(*) AS n FROM evidence GROUP BY phase,result
)
SELECT (SELECT count(*) FROM candidates)::text || '|' ||
       coalesce(string_agg(phase||':'||result||':'||n,',' ORDER BY phase,result),'') AS migo_notice_counts
FROM groups;

-- Match both NoticeQueue.ReadDelays predicates using the same cutoff.
-- The final lease is a subset of 'elapsed' above, never a pending delivery.
SELECT @waiting_minutes@::text || '|' || count(*) FILTER (WHERE attempts<4) || '|' ||
       count(*) FILTER (WHERE state='ready' AND attempts=0) || ',' ||
       count(*) FILTER (WHERE state='ready' AND attempts>0) || ',' ||
       count(*) FILTER (WHERE state='leased' AND attempts<4) || '|' ||
       count(*) FILTER (WHERE state='leased' AND attempts=4) AS migo_notice_waiting
FROM club.outbox
WHERE tenant=1 AND venue=1 AND state IN ('ready','leased')
  AND ((state='ready' AND attempts<4) OR (state='leased' AND attempts BETWEEN 1 AND 4))
  AND available_at<=transaction_timestamp()-make_interval(mins=>@waiting_minutes@);

-- Manual inbox recovery deliberately does not change outbox state or prove
-- channel delivery. Older installations have neither review table.
DO $review$
DECLARE
    totals text;
BEGIN
    IF to_regclass('club.notice_repeat') IS NULL AND to_regclass('club.notice_policy') IS NULL
       AND to_regprocedure('club.notice_retry(int,int,int,text)') IS NULL THEN
        totals := 'legacy';
    ELSE
        WITH checked AS (
            SELECT a.actor, (q.state='dead' AND q.attempts=4 AND i.id IS NOT NULL AND
                (i.recipient,i.kind,i.starts,i.court,i.created,i.expires) IS NOT DISTINCT FROM
                (q.recipient,q.kind,q.starts,q.court,q.created,q.expires) AND
                q.created<=a.repeated_at AND (q.expires IS NULL OR a.repeated_at<q.expires) AND
                (next_rule.revision IS NULL OR next_rule.changed_at>=a.repeated_at) AND
                ((a.rule=0 AND a.actor='owner') OR
                 (p.changed_at<=a.repeated_at AND (a.actor='owner' OR (a.actor='admin' AND p.admin))))) IS TRUE AS matches
            FROM club.notice_repeat a
            LEFT JOIN club.outbox q ON (q.tenant,q.venue,q.id)=(a.tenant,a.venue,a.event_id)
            LEFT JOIN club.inbox i ON (i.tenant,i.venue,i.id)=(a.tenant,a.venue,a.event_id)
            LEFT JOIN club.notice_policy p ON (p.tenant,p.tenant_id,p.revision)=(a.tenant,a.tenant_id,a.rule)
            LEFT JOIN club.notice_policy next_rule ON next_rule.tenant=a.tenant AND next_rule.revision=a.rule::bigint+1
            WHERE a.tenant=1 AND a.venue=1
        )
        SELECT count(*) || '|' || count(*) FILTER (WHERE matches AND actor='owner') || ',' ||
               count(*) FILTER (WHERE matches AND actor='admin') || ',' || count(*) FILTER (WHERE NOT matches)
        INTO totals FROM checked;
    END IF;
    PERFORM set_config('club.review_counts',totals,true);
END $review$;
SELECT current_setting('club.review_counts') AS migo_notice_review;

-- A legacy acknowledgement can have the right key but the wrong body.
-- Reconcile all done rows separately from dead jobs, delayed leases and
-- manual recovery. Expiry at inspection is not proof of expiry at dispatch.
WITH completed AS (
    SELECT CASE WHEN i.id IS NULL AND q.expires<=transaction_timestamp() THEN 'expired'
                WHEN i.id IS NULL THEN 'absent'
                WHEN (i.recipient,i.kind,i.starts,i.court,i.created,i.expires) IS DISTINCT FROM
                     (q.recipient,q.kind,q.starts,q.court,q.created,q.expires) THEN 'different'
                ELSE 'matching' END AS result,
           b.attempt IS NOT NULL AND coalesce(a.resolution,a.outcome) IS DISTINCT FROM 'failed' AS invalid_sequence
    FROM club.outbox q LEFT JOIN club.inbox i USING(tenant,venue,id)
    LEFT JOIN club.delivery b ON (b.tenant,b.venue,b.event_id,b.attempt)=(q.tenant,q.venue,q.id,2)
    LEFT JOIN club.delivery a ON (a.tenant,a.venue,a.event_id,a.attempt)=(b.tenant,b.venue,b.event_id,1)
    WHERE q.tenant=1 AND q.venue=1 AND q.state='done'
)
SELECT count(*) || '|' || count(*) FILTER (WHERE result='matching') || ',' ||
       count(*) FILTER (WHERE result='different') || ',' ||
       count(*) FILTER (WHERE result='absent') || ',' ||
       count(*) FILTER (WHERE result='expired') || '|' ||
       count(*) FILTER (WHERE result='matching' AND invalid_sequence) AS migo_notice_done
FROM completed;
COMMIT;
SELECT 'ok' AS migo_notice_complete;
