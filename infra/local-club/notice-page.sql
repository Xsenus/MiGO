-- Read only. The cursor identifies a position in the exhausted queue, even
-- when recovery has since moved this particular row out of the selected group.
CREATE FUNCTION club.notice_page(t int,v int,policy_version int,prior text,subset text)
RETURNS TABLE(handle text,recipient text,kind text,starts timestamptz,court int,created timestamptz,
    expires timestamptz,status text,by_role text,own boolean,repeated_at timestamptz)
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    earlier timestamptz;
    tie uuid;
BEGIN
    IF subset IS NULL OR subset NOT IN ('missing','different','repeated') THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock_shared(hashtextextended('club:notice:'||t,0));
    IF NOT EXISTS(SELECT FROM club.notice_rights(t,v) p WHERE p.permitted AND p.revision=policy_version)
    THEN RETURN; END IF;
    IF prior IS NOT NULL THEN
        SELECT q.created,q.id INTO earlier,tie FROM club.outbox q WHERE q.tenant=t AND q.venue=v
            AND q.state='dead' AND q.attempts=4
            AND encode(sha256(int4send(q.tenant)||int4send(q.venue)||uuid_send(q.id)),'hex')=prior;
        IF NOT FOUND THEN RAISE EXCEPTION 'Notice page changed' USING ERRCODE='40001'; END IF;
    END IF;
    RETURN QUERY
        WITH page AS MATERIALIZED (
            SELECT q.id,q.recipient,q.kind,q.starts,q.court,q.created,q.expires,a.actor,a.staff_id,a.repeated_at
            FROM club.outbox q
            LEFT JOIN club.inbox i ON (i.tenant,i.venue,i.id)=(t,v,q.id)
            LEFT JOIN club.notice_repeat a ON (a.tenant,a.venue,a.event_id)=(t,v,q.id)
            WHERE q.tenant=t AND q.venue=v AND q.state='dead' AND q.attempts=4
                AND (prior IS NULL OR (q.created,q.id)<(earlier,tie))
                AND subset=CASE WHEN i.id IS NULL THEN 'missing'
                    WHEN (i.recipient,i.kind,i.starts,i.court,i.created,i.expires) IS DISTINCT FROM
                         (q.recipient,q.kind,q.starts,q.court,q.created,q.expires) THEN 'different'
                    WHEN a.event_id IS NOT NULL THEN 'repeated' ELSE 'present' END
            ORDER BY q.created DESC,q.id DESC LIMIT 11
        )
        -- Only a page of missing messages can take recipient locks.
        SELECT encode(sha256(int4send(t)||int4send(v)||uuid_send(p.id)),'hex'),
            p.recipient,p.kind,p.starts,p.court,p.created,p.expires,
            CASE WHEN subset<>'missing' THEN subset
                WHEN p.expires<=clock_timestamp() THEN 'expired'
                WHEN NOT club.notice_recipient(t,v,p.recipient) THEN 'blocked'
                WHEN p.expires<=clock_timestamp() THEN 'expired'
                ELSE 'absent' END,
            CASE WHEN subset='repeated' THEN p.actor END,
            coalesce(subset='repeated' AND p.actor=club.actor() AND p.staff_id=club.staff_id(),false),
            CASE WHEN subset='repeated' THEN p.repeated_at END
        FROM page p ORDER BY p.created DESC,p.id DESC;
END $$;
ALTER FUNCTION club.notice_page(int,int,int,text,text) OWNER TO club_notice_review;
REVOKE ALL ON FUNCTION club.notice_page(int,int,int,text,text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.notice_page(int,int,int,text,text) TO club_runtime;
