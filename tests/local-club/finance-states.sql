BEGIN;
DO $$ DECLARE site record;
BEGIN
  FOR site IN SELECT tenant,venue FROM club.access WHERE actor='player' LOOP
    PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true),
        set_config('club.actor','player',true);
    UPDATE club.entry SET status=CASE WHEN number%4=1 THEN 'attended' ELSE 'cancelled' END,
        payment=CASE WHEN number%4=1 THEN 'paid' ELSE 'requested' END,version=3
      WHERE tenant=site.tenant AND venue=site.venue AND number%4<>0;
    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
    SELECT e.tenant,e.venue,CASE WHEN e.status='attended' THEN 'admin' ELSE 'player' END,
        gen_random_uuid(),decode(repeat('00',32),'hex'),
        CASE WHEN e.status='attended' THEN 'attend' ELSE 'cancel' END,e.id,e.version,to_jsonb(e)
    FROM club.entry e WHERE e.tenant=site.tenant AND e.venue=site.venue AND e.version=3;
    INSERT INTO club.refund_ack(tenant,venue,entry_id,version,customer,amount,currency,provider)
    SELECT tenant,venue,id,version,customer,price,currency,provider
    FROM club.entry WHERE tenant=site.tenant AND venue=site.venue AND number%4=3;
  END LOOP;
END $$;
ANALYZE club.receipt;
ANALYZE club.entry;
ANALYZE club.payment_order;
ANALYZE club.refund_ack;
ANALYZE club.refund_part;
ANALYZE club.refund_event;
SELECT count(*) AS all_refunds FROM club.refund_ack;
COMMIT;
