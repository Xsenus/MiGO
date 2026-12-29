"""LocalClub finance timing. Only runs on a newly generated, disposable PostgreSQL 18 cluster."""
import argparse
from pathlib import Path
import re
from statistics import median
import subprocess
from tempfile import TemporaryDirectory
from types import SimpleNamespace

from check_coach_statement import offline
from run_local_club import clean_environment, port, run


# Two receipts and one applied event per booking, covering the whole week at three sites.
SEED = b"""BEGIN;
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
COMMIT;"""

# Evolve only the anonymous benchmark created by SEED. No background worker
# runs in single-user mode, so pending and confirmed refunds stay distinct.
MIXED = b"""BEGIN;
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
COMMIT;"""

# Run in the database with the application's role. No network or CSV overhead in the samples.
MEASURE = b"""BEGIN READ ONLY;
SET LOCAL ROLE club_runtime;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
SET LOCAL club.actor='finance';
DO $$
DECLARE i int; ok boolean; started timestamptz; durations int[] := '{}';
BEGIN
    FOR i IN 1..110 LOOP
        started := clock_timestamp();
        SELECT count(*)=252 AND count(DISTINCT ref)=252 AND
               bool_and(matched AND amount=120000) AND
               count(*) FILTER(WHERE state='confirmed' AND payment_state='paid')=@confirmed@ AND
               count(*) FILTER(WHERE state='attended' AND payment_state='paid')=@other@ AND
               count(*) FILTER(WHERE state='cancelled' AND payment_state='requested')=@other@ AND
               count(*) FILTER(WHERE state='cancelled' AND payment_state='refunded')=@other@ INTO ok
        FROM club.reconciliation(1,1,'2044-02-01 02:00Z','2044-02-08 02:00Z');
        IF ok IS NOT TRUE THEN RAISE EXCEPTION 'Wrong report count'; END IF;
        IF i>10 THEN
            durations:=array_append(durations,(extract(epoch from clock_timestamp()-started)*1000000)::int);
        END IF;
    END LOOP;
    PERFORM set_config('club.timings',array_to_string(durations,','),true);
END $$;
SELECT current_setting('club.timings') AS times_us;
EXPLAIN (ANALYZE,BUFFERS,COSTS OFF,TIMING OFF)
SELECT * FROM club.reconciliation(1,1,'2044-02-01 02:00Z','2044-02-08 02:00Z');
COMMIT;"""


def measurement(mixed):
    return MEASURE.replace(b"@confirmed@", b"63" if mixed else b"252").replace(b"@other@", b"63" if mixed else b"0")


def check(mixed=False):
    clean = clean_environment()
    if not subprocess.check_output(["initdb", "--version"], env=clean).startswith(b"initdb (PostgreSQL) 18."):
        raise SystemExit("PostgreSQL 18 required")
    with TemporaryDirectory(prefix="migo-finance-read-") as directory:
        root = Path(directory).resolve()
        options = SimpleNamespace(append_staff=None, staff_codes=None, staff_roster=None,
                                  database_only=True, port=port())
        run(options, clean, root)
        if b'all_orders = "756"' not in offline(root, clean, SEED):
            raise AssertionError("Expected 3 x 252 paid orders")
        if mixed and b'all_refunds = "189"' not in offline(root, clean, MIXED):
            raise AssertionError("Expected 3 x 63 confirmed refunds")
        print("Profile: " + ("confirmed, attended, requested, refunded" if mixed else "paid"))
        for trial in range(1, 4):
            result = offline(root, clean, measurement(mixed))
            sample, = re.findall(rb'times_us = "([0-9,]+)"', result)
            values = sorted(int(t) / 1000 for t in sample.split(b","))
            if len(values) != 100:
                raise AssertionError("Incomplete report timing")
            hits = re.search(rb"Buffers: shared hit=([0-9]+)", result)
            print(f"Finance {trial}: 252 bookings, 100 reads, median {median(values):.3f} ms, "
                  f"p95 {values[94]:.3f} ms, p99 {values[98]:.3f} ms, "
                  f"shared hits on next read {int(hits[1]) if hits else 'unavailable'}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--mixed", action="store_true", help="Include visits and both stages of cancellation.")
    check(parser.parse_args().mixed)
