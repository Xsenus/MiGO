"""Stand-only audit/outbox contract for ordinary D4, separate from Move and enrolled Hold."""
import json

from persistent_move_restore_proof import quoted_roles
from probe_joined_session import metadata
from probe_resolver_acl import bootstrap, require, sql_result
from run_stand import ROOT

RECORDER = "migo_d4_recorder"
AUDIT = "migo_d4_effect.audit_transition"
OUTBOX = "migo_d4_effect.outbox_event"
IDENTITY = ("tenant_id", "venue_id", "booking_id", "snapshot_id")
DDL = ROOT / "infra/stand/d4-confirm-effects.sql"


def verify_pairs(data):
    message = "D4: expected one exact audit and one matching outbox entry per confirmed receipt."

    def key(row):
        require(all(isinstance(row.get(k), str) and row[k] for k in IDENTITY), message)
        return tuple(row[k] for k in IDENTITY)

    receipts = data["migo_d4_confirm.receipt"]
    required = {key(row) for row in receipts if row.get("operation") == "confirm_booking"}
    require(len(required) == len(receipts), message)

    def index(rows):
        pairs = {}
        for row in rows:
            identity = key(row)
            require(row.keys() == {*IDENTITY, "event_kind", "event_version", "recorded_at"}
                    and row["event_kind"] == "booking.confirmed" and type(row["event_version"]) is int
                    and row["event_version"] == 1 and isinstance(row["recorded_at"], str) and row["recorded_at"]
                    and identity in required and identity not in pairs, message)
            pairs[identity] = row["recorded_at"]
        require(pairs.keys() == required, message)
        return pairs

    require(index(data[AUDIT]) == index(data[OUTBOX]), message)


def check_recorder(db):
    expected = {(RECORDER, "USAGE", "migo_d4_effect", ""),
                (RECORDER, "EXECUTE", "migo_d4_effect.record_confirm()", "")}
    expected.update((RECORDER, "INSERT", table, field)
                    for table in (AUDIT, OUTBOX) for field in (*IDENTITY, "recorded_at"))
    access = json.loads(bootstrap(db, "D4 recorder permissions", metadata(quoted_roles([RECORDER]))))
    require({tuple(row) for row in access["rights"]} == expected and access["actors"] == {RECORDER: True}
            and access["owners"] and not access["memberships"], "D4: unexpected recorder permissions.")
    require(bootstrap(db, "D4 effect guards", """
        WITH effects AS (
            SELECT oid,relowner,relrowsecurity,relforcerowsecurity FROM pg_class
            WHERE relnamespace='migo_d4_effect'::regnamespace AND relkind='r'
        )
        SELECT (SELECT count(*)=2 AND bool_and(relowner='migo_owner'::regrole AND relrowsecurity
                                              AND relforcerowsecurity) FROM effects)
           AND (SELECT count(*)=2 AND bool_and(polcmd='a' AND polroles=ARRAY['migo_d4_recorder'::regrole]::oid[]
                                               AND polwithcheck IS NOT NULL)
                FROM pg_policy p JOIN effects e ON p.polrelid=e.oid)
           AND (SELECT count(*)=2 FROM pg_trigger t JOIN effects e ON t.tgrelid=e.oid
                WHERE tgname='d4_immutable' AND tgenabled='O' AND tgtype=27
                  AND tgfoid='migo_booking.reject_existing_change()'::regprocedure)
           AND (SELECT count(*)=4 AND bool_and(c.convalidated AND c.contype='f'
                              AND c.condeferred=(c.conname LIKE '%requires%') AND c.condeferrable=c.condeferred)
                FROM pg_constraint c
                WHERE c.conrelid IN (SELECT oid FROM effects UNION ALL SELECT 'migo_d4_confirm.receipt'::regclass)
                  AND c.conname IN ('d4_audit_receipt','d4_outbox_audit','d4_receipt_requires_audit','d4_audit_requires_outbox'))
           AND EXISTS (SELECT FROM pg_trigger t JOIN pg_proc p ON p.oid=t.tgfoid
                WHERE t.tgrelid='migo_d4_confirm.receipt'::regclass AND t.tgname='d4_record_confirm'
                  AND t.tgenabled='O' AND t.tgtype=5 AND t.tgqual IS NULL AND NOT t.tgisinternal
                  AND p.oid='migo_d4_effect.record_confirm()'::regprocedure AND p.prosecdef
                  AND p.proowner='migo_d4_recorder'::regrole AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp'])
           AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname LIKE 'migo_%'
                  AND rolname NOT IN ('migo_bootstrap','migo_d4_recorder','migo_owner')
                  AND (has_schema_privilege(oid,'migo_d4_effect','USAGE,CREATE')
                    OR has_function_privilege(oid,'migo_d4_effect.record_confirm()','EXECUTE')
                    OR has_any_column_privilege(oid,'migo_d4_effect.audit_transition','SELECT,INSERT,UPDATE,REFERENCES')
                    OR has_any_column_privilege(oid,'migo_d4_effect.outbox_event','SELECT,INSERT,UPDATE,REFERENCES')));
        """) == "t", "D4: unexpected effect schema, recorder or access outside the recorder.")


def install(db):
    bootstrap(db, "D4 isolated audit and outbox", "BEGIN;\n" + DDL.read_text(encoding="utf-8") + "\nCOMMIT;")
    check_recorder(db)
    # Force just the relevant dependency inside a transaction. No fake D3 booking or effect can commit.
    missing = """
        BEGIN;
        ALTER TABLE migo_d4_confirm.receipt DISABLE TRIGGER d4_record_confirm;
        INSERT INTO migo_d4_confirm.receipt
        VALUES ('10000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000006',
                'confirm_booking','fixture-missing-event', decode(repeat('ab',32),'hex'),
                '20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000089',
                '50000000-0000-0000-0000-000000000089');
        """
    for name, setup in (("migo_d4_confirm.d4_receipt_requires_audit", ""),
                        ("migo_d4_effect.d4_audit_requires_outbox", """
                            INSERT INTO migo_d4_effect.audit_transition
                                (tenant_id,venue_id,booking_id,snapshot_id,recorded_at)
                            SELECT tenant_id,venue_id,booking_id,snapshot_id,clock_timestamp()
                            FROM migo_d4_confirm.receipt;
                        """)):
        result = db.psql("migo_bootstrap", "migo_stand",
                         sql=missing + setup + f"SET CONSTRAINTS {name} IMMEDIATE; ROLLBACK;")
        sql_result(result, "D4 missing effect", expected_failure="23503")
        require(name.split(".")[1] in result.stderr, "D4: unexpected missing effect constraint.")
    check_recorder(db)
    print("Confirm effects D4: missing audit or outbox denied by exact deferred FK before LOGIN.", flush=True)


def check_source(db, *, with_availability=False):
    # Fixed expectations for the two separate synthetic profiles. The D5 capacity
    # seeds have no D4 receipts. None may produce its own ordinary event pair.
    receipts, allocations = (5, 8) if with_availability else (3, 5)
    # xmin is meaningful here on the fresh source only, never as a durable version on the copy.
    require(bootstrap(db, "D4 receipt transaction", f"""
        SELECT (SELECT count(*) FROM migo_d4_confirm.receipt)={receipts}
           AND (SELECT count(*) FROM migo_d4_effect.audit_transition)={receipts}
           AND (SELECT count(*) FROM migo_d4_effect.outbox_event)={receipts}
           AND count(*)={allocations} AND count(DISTINCT r.xmin::text)={receipts} AND
               bool_and(r.xmin=b.xmin AND r.xmin=s.xmin AND r.xmin=q.xmin AND r.xmin=a.xmin
                        AND r.xmin=u.xmin AND u.xmin=o.xmin AND u.recorded_at=o.recorded_at)
        FROM migo_d4_confirm.receipt r
        JOIN migo_booking.booking b ON (b.tenant_id,b.id)=(r.tenant_id,r.booking_id)
        JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id)=(r.tenant_id,r.booking_id,r.snapshot_id)
        JOIN migo_booking.snapshot_requirement q ON (q.tenant_id,q.booking_id,q.snapshot_id)=(r.tenant_id,r.booking_id,r.snapshot_id)
        JOIN migo_booking.allocation a ON (a.tenant_id,a.booking_id,a.requirement_id)=(q.tenant_id,q.booking_id,q.id)
        JOIN migo_d4_effect.audit_transition u ON (u.tenant_id,u.venue_id,u.booking_id,u.snapshot_id)=
            (r.tenant_id,r.venue_id,r.booking_id,r.snapshot_id)
        JOIN migo_d4_effect.outbox_event o ON (o.tenant_id,o.venue_id,o.booking_id,o.snapshot_id)=
            (r.tenant_id,r.venue_id,r.booking_id,r.snapshot_id);
        """) == "t", "D4: events outside the original booking transaction.")
    for table in (AUDIT, OUTBOX):
        for command in (f"UPDATE {table} SET recorded_at=recorded_at", f"DELETE FROM {table}"):
            result = db.psql("migo_bootstrap", "migo_stand", sql=f"BEGIN; {command}; ROLLBACK;")
            sql_result(result, "D4 immutable effect", expected_failure="23514")
            require("d3_immutable_fact" in result.stderr, "D4: unexpected change rejection.")
    result = db.psql("migo_bootstrap", "migo_stand", sql="BEGIN;\n" + DDL.read_text(encoding="utf-8") + "\nROLLBACK;")
    sql_result(result, "D4 no backfill", expected_failure="23514")
    require("d4_no_backfill" in result.stderr, "D4: expected rejection of historical receipts.")
    print(f"Confirm effects D4: {receipts} distinct commits with matched receipt, booking, audit and outbox. "
          "UPDATE, DELETE and backfill rejected.", flush=True)
