-- When a legacy insert won the unique key, ON CONFLICT alone says nothing
-- about the message. Check the final row after the dispatcher's single command.
-- Both queue and inbox remain scoped. The dispatcher cannot read the inbox.
CREATE OR REPLACE FUNCTION club.check_inbox_delivery() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
DECLARE
    message club.inbox%ROWTYPE;
BEGIN
    IF club.scoped(NEW.tenant,NEW.venue) IS NOT TRUE THEN
        RAISE EXCEPTION 'Unexpected delivery scope' USING ERRCODE='42501';
    END IF;
    SELECT * INTO message FROM club.inbox i
    WHERE (i.tenant,i.venue,i.id)=(NEW.tenant,NEW.venue,NEW.id);
    IF FOUND THEN
        IF (message.recipient,message.kind,message.starts,message.court,message.created,message.expires)
           IS NOT DISTINCT FROM (NEW.recipient,NEW.kind,NEW.starts,NEW.court,NEW.created,NEW.expires)
        THEN RETURN NULL; END IF;
    ELSIF NEW.expires IS NOT NULL AND NEW.expires<=clock_timestamp() THEN
        RETURN NULL;
    END IF;
    RAISE EXCEPTION 'Inbox does not match the queued event'
        USING ERRCODE='23514',CONSTRAINT='inbox_delivery_match';
END $$;
ALTER FUNCTION club.check_inbox_delivery() OWNER TO club_channels;
REVOKE ALL ON FUNCTION club.check_inbox_delivery() FROM PUBLIC;
CREATE OR REPLACE TRIGGER inbox_delivery_match AFTER UPDATE OF state ON club.outbox
    FOR EACH ROW WHEN (OLD.state='leased' AND NEW.state='done')
    EXECUTE FUNCTION club.check_inbox_delivery();

-- Hide both consent revisions from the simulator on a mismatch. The existing
-- LEFT JOIN then produces a terminal skip, including for a fallback attempt.
-- This narrows the existing policy without granting new outbox columns.
-- Use the same predicate on new clubs and on all supported earlier schemas.
DO $policy$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_policy WHERE polrelid='club.outbox'::regclass
                   AND polname='matching_channel_input') THEN
        CREATE POLICY matching_channel_input ON club.outbox AS RESTRICTIVE FOR SELECT TO club_channels
            USING (false);
    END IF;
END $policy$;
ALTER POLICY matching_channel_input ON club.outbox
    USING (EXISTS (SELECT FROM club.inbox i
        WHERE (i.tenant,i.venue,i.id)=(outbox.tenant,outbox.venue,outbox.id)
          AND (i.recipient,i.kind,i.starts,i.court,i.created,i.expires) IS NOT DISTINCT FROM
              (outbox.recipient,outbox.kind,outbox.starts,outbox.court,outbox.created,outbox.expires)));

-- Only the directory can check the current grant here. Keep this read-only:
-- delivery_version takes a row lock and is for routing, not calendar reads.
CREATE OR REPLACE FUNCTION club.inbox_recipient(t int,v int) RETURNS text
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT CASE WHEN club.allowed(t,v) THEN club.actor() END
$$;
ALTER FUNCTION club.inbox_recipient(int,int) OWNER TO club_directory;
REVOKE ALL ON FUNCTION club.inbox_recipient(int,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.inbox_recipient(int,int) TO club_channels;

-- Under club_channels, matching_channel_input requires the full message to
-- match. channel_input reads the scoped inbox independently of the runtime
-- policy below. The caller never gains access to the underlying queue.
CREATE OR REPLACE FUNCTION club.inbox_visible(t int,v int,event_key uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog,pg_temp AS $$
    SELECT EXISTS (SELECT FROM club.outbox q
        WHERE (q.tenant,q.venue,q.id)=(t,v,event_key)
          AND q.recipient=club.inbox_recipient(t,v))
$$;
ALTER FUNCTION club.inbox_visible(int,int,uuid) OWNER TO club_channels;
REVOKE ALL ON FUNCTION club.inbox_visible(int,int,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION club.inbox_visible(int,int,uuid) TO club_runtime;

-- This also filters my_attempts through its existing inbox lookup. The
-- separate review role retains the evidence needed to diagnose a mismatch.
DO $reader$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_policy WHERE polrelid='club.inbox'::regclass
                   AND polname='verified_inbox') THEN
        CREATE POLICY verified_inbox ON club.inbox AS RESTRICTIVE FOR SELECT TO club_runtime
            USING (false);
    END IF;
END $reader$;
ALTER POLICY verified_inbox ON club.inbox
    USING (club.inbox_visible(tenant,venue,id));
