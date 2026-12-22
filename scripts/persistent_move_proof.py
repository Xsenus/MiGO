"""Дополнительная проба двух DB акторов над временным C1 каталогом."""

import json
import secrets
import subprocess

from run_stand import ROOT
from persistent_move_receipt_proof import verify_move_receipt

DDL = ROOT / "infra/stand/c2-persistent-write.sql"
SEED = ROOT / "infra/stand/c2-persistent-write-fixture.sql"
RECEIPT = ROOT / "infra/stand/c3-receipt.sql"
EFFECTS = ROOT / "infra/stand/c7-move-effects.sql"


def verify_persistent_move(db, dotnet, probe, resolve_password, *, with_receipt=False):
    if db.bootstrap_sql("""
        SELECT to_regnamespace('migo_c2_gate') IS NULL AND to_regnamespace('migo_c2_control') IS NULL
            AND to_regnamespace('migo_c3_receipt') IS NULL AND to_regnamespace('migo_c7_effect') IS NULL
            AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ('migo_c2_writer','migo_c2_revoker_a','migo_c2_revoker_b','migo_c7_reader'));
        """) != "t":
        raise RuntimeError("C2 может использовать только свежие испытательные схемы и роли.")

    writer, revoke_a, revoke_b = (secrets.token_hex(24) for _ in range(3))
    db.bootstrap_sql(f"""
        BEGIN;
        CREATE ROLE migo_c2_writer LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS
            NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{writer}';
        CREATE ROLE migo_c2_revoker_a LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS
            NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{revoke_a}';
        CREATE ROLE migo_c2_revoker_b LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS
            NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{revoke_b}';
        CREATE ROLE migo_c7_reader NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS
            NOCREATEDB NOCREATEROLE NOREPLICATION;
        GRANT CONNECT ON DATABASE migo_stand TO migo_c2_writer,migo_c2_revoker_a,migo_c2_revoker_b,migo_c7_reader;
        SET LOCAL ROLE migo_owner;
        {DDL.read_text(encoding="utf-8")}
        {SEED.read_text(encoding="utf-8")}
        {RECEIPT.read_text(encoding="utf-8")}
        {EFFECTS.read_text(encoding="utf-8")}
        COMMIT;
        """)
    try:
        proof = subprocess.run(
            [dotnet, probe, "--persistent-booking-move", db.socket], cwd=ROOT, env=db.env,
            input="\n".join([resolve_password, writer, revoke_a, revoke_b, db.owner_password]) + "\n",
            text=True, capture_output=True, timeout=27,
        )
        marker = "Persistent move 105-05C2: real advisory waits"
        if proof.returncode != 0 or not any(line.startswith(marker) for line in proof.stdout.splitlines()):
            reason = next((s for s in proof.stderr.splitlines()
                           if s.startswith("Persistent move: ") and len(s) <= 180), "без безопасного сообщения")
            raise RuntimeError(f"C2 не подтверждён (код {proof.returncode}): {reason}")

        raw = db.bootstrap_sql("""
            SELECT json_build_object(
              'links', ARRAY(SELECT json_build_array(tenant_id::text,venue_id::text,id::text,item_id::text)
              FROM migo_c1_read.booking WHERE item_id IS NOT NULL ORDER BY tenant_id,venue_id,id),
              'active', ARRAY(SELECT active FROM migo_c1_read.membership
                WHERE account_id='30000000-0000-0000-0000-000000000006' ORDER BY tenant_id)
            );
            """)
        expected = {
            "active": [False, False],
            "links": [[f"10000000-0000-0000-0000-{tenant:012d}", f"20000000-0000-0000-0000-{venue:012d}",
                       "40000000-0000-0000-0000-000000000006", f"60000000-0000-0000-0000-{item:012d}"]
                      for tenant, venue, item in [(1, 1, 1), (1, 2, 3), (2, 1, 5)]],
        }
        if json.loads(raw) != expected:
            raise RuntimeError("Независимый снимок связей/отзывов не совпал после обоих порядков COMMIT.")
        if with_receipt:
            verify_move_receipt(db, dotnet, probe, resolve_password, writer, revoke_a, revoke_b)
    finally:
        db.bootstrap_sql("""
            BEGIN;
            ALTER ROLE migo_c2_writer NOLOGIN PASSWORD NULL;
            ALTER ROLE migo_c2_revoker_a NOLOGIN PASSWORD NULL;
            ALTER ROLE migo_c2_revoker_b NOLOGIN PASSWORD NULL;
            ALTER ROLE migo_c7_reader NOLOGIN PASSWORD NULL;
            REVOKE CONNECT ON DATABASE migo_stand FROM migo_c2_writer,migo_c2_revoker_a,migo_c2_revoker_b,migo_c7_reader;
            COMMIT;
            """)
        if db.bootstrap_sql("""
            SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ('migo_c2_writer','migo_c2_revoker_a','migo_c2_revoker_b','migo_c7_reader')
                 AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
                AND COALESCE((SELECT bool_and(pg_terminate_backend(pid, 500)) FROM pg_stat_activity
                 WHERE datname='migo_stand' AND usename IN ('migo_c2_writer','migo_c2_revoker_a','migo_c2_revoker_b','migo_c7_reader')), true);
            """) != "t":
            raise RuntimeError("C2 испытательные LOGIN не закрыты.")
        db.bootstrap_sql("""
            BEGIN;
            ALTER POLICY tenant_scope ON migo_c1_read.tenant_state TO migo_owner,migo_c1_reader;
            ALTER POLICY tenant_scope ON migo_c1_read.membership TO migo_owner,migo_c1_reader;
            ALTER POLICY tenant_scope ON migo_c1_read.session TO migo_owner,migo_c1_reader;
            ALTER POLICY tenant_scope ON migo_c1_read.venue_grant TO migo_owner,migo_c1_reader;
            ALTER POLICY tenant_scope ON migo_c1_read.venue_calendar_projection TO migo_owner,migo_c1_reader;
            ALTER POLICY tenant_scope ON migo_c1_read.booking TO migo_owner,migo_c1_reader;
            DROP SCHEMA migo_c2_gate,migo_c2_control,migo_c3_receipt,migo_c7_effect CASCADE;
            ALTER TABLE migo_c1_read.booking DROP COLUMN revision;
            ALTER TABLE migo_c1_read.booking DROP COLUMN item_id;
            DROP TABLE migo_c1_read.booking_item;
            ALTER FUNCTION migo_c1_read.advance_data_revision() SECURITY INVOKER;
            DROP OWNED BY migo_c2_writer,migo_c2_revoker_a,migo_c2_revoker_b,migo_c7_reader;
            DROP ROLE migo_c2_writer,migo_c2_revoker_a,migo_c2_revoker_b,migo_c7_reader;
            COMMIT;
            """)
        if db.bootstrap_sql("""
            SELECT to_regnamespace('migo_c2_gate') IS NULL AND to_regnamespace('migo_c2_control') IS NULL
               AND to_regnamespace('migo_c3_receipt') IS NULL AND to_regnamespace('migo_c7_effect') IS NULL\n               AND to_regclass('migo_c1_read.booking_item') IS NULL
               AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ('migo_c2_writer','migo_c2_revoker_a','migo_c2_revoker_b','migo_c7_reader'))
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ('migo_c2_writer','migo_c2_revoker_a','migo_c2_revoker_b','migo_c7_reader'));
            """) != "t":
            raise RuntimeError("C2 роли, сессии или fixture-объекты ещё существуют.")
    print(next(line for line in proof.stdout.splitlines() if line.startswith(marker)), flush=True)
    print("Persistent move 105-05C2: independent exact two-tenant snapshot; writable fixture grants and logins removed.",
          flush=True)
