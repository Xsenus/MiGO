BEGIN;
DO $$ DECLARE site record;
BEGIN
  IF EXISTS(SELECT FROM club.entry) THEN RAISE EXCEPTION 'expect empty fixture'; END IF;
  FOR site IN SELECT tenant,venue FROM club.access WHERE actor='player' LOOP
    PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true),
        set_config('club.actor','player',true);
    INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version,provider)
    SELECT site.tenant,site.venue,gen_random_uuid(),'player',c,false,slot,slot+interval '1 hour',120000,
           'confirmed','paid',2,'local'
    FROM generate_series(1,3) c CROSS JOIN generate_series(0,6) d CROSS JOIN generate_series(0,11) h
    CROSS JOIN LATERAL (SELECT timestamptz '2044-02-01 02:00Z' + make_interval(days=>d,hours=>h) AS slot) a;
    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot,tariff_revision)
    SELECT e.tenant,e.venue,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),x.a,e.id,x.v,
        to_jsonb(e)||jsonb_build_object('payment',x.p,'version',x.v,'provider',CASE WHEN x.v=2 THEN 'local' END)
        || CASE WHEN x.v=2 THEN '{}'::jsonb ELSE jsonb_build_object('pricing',jsonb_build_object(
            'format',1,'tenant',e.tenant,'venue',e.venue,'entry',e.id,'version',1,'tariffRevision',1,
            'amounts',jsonb_build_object('currency','RUB','court',120000,'coach',null,'total',120000))) END,
        CASE WHEN x.v=1 THEN 1 END
    FROM club.entry e CROSS JOIN (VALUES('book',1,'unpaid'),('pay',2,'paid')) AS x(a,v,p)
    WHERE e.tenant=site.tenant AND e.venue=site.venue;
  END LOOP;
END $$;
ANALYZE club.receipt;
ANALYZE club.entry;
ANALYZE club.payment_order;
ANALYZE club.payment_event;
SELECT count(*) AS all_orders FROM club.payment_order;
COMMIT;
