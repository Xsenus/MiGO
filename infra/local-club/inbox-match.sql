-- When a legacy insert won the unique key, ON CONFLICT alone says nothing
-- about the message. Check the final row after the dispatcher's single command.
-- Both queue and inbox remain scoped. The dispatcher cannot read the inbox.
CREATE FUNCTION club.check_inbox_delivery() RETURNS trigger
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
CREATE TRIGGER inbox_delivery_match AFTER UPDATE OF state ON club.outbox
    FOR EACH ROW WHEN (OLD.state='leased' AND NEW.state='done')
    EXECUTE FUNCTION club.check_inbox_delivery();

-- Hide both consent revisions from the simulator on a mismatch. The existing
-- LEFT JOIN then produces a terminal skip, including for a fallback attempt.
-- This narrows the existing policy without granting new outbox columns.
CREATE POLICY matching_channel_input ON club.outbox AS RESTRICTIVE FOR SELECT TO club_channels
    USING (EXISTS (SELECT FROM club.inbox i
        WHERE (i.tenant,i.venue,i.id)=(outbox.tenant,outbox.venue,outbox.id)
          AND (i.recipient,i.kind,i.starts,i.court,i.created,i.expires) IS NOT DISTINCT FROM
              (outbox.recipient,outbox.kind,outbox.starts,outbox.court,outbox.created,outbox.expires)));
