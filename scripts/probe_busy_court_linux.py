"""Read the same synthetic court matrix on a private PG18 Stand after the EF migrations."""
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog
from persistent_move_restore_proof import cluster_marker
from probe_booking_confirm import migrate as apply_confirm
from probe_booking_hold import migrate as apply_hold
from probe_booking_holder import migrate as apply_holder
from probe_booking_ledger import install_extension, migrate as apply_ledger
from probe_booking_promotion import migrate as apply_promotion
from probe_busy_court import check_report
from probe_effective_availability import migrate as apply_availability
from probe_resolver_acl import require
from probe_session_store import apply_sessions, fixture_roles
from run_stand import Database, ROOT, clean_env


def migrate(db):
    db.bootstrap()
    db.migrate("dotnet", MIGRATOR, prove_failure=False)
    apply_catalog(db, "dotnet")
    fixture_roles(db)
    apply_sessions(db, "dotnet")
    install_extension(db)
    for apply in (apply_ledger, apply_confirm, apply_availability, apply_hold, apply_promotion, apply_holder):
        apply(db, "dotnet")
    db.assert_migrator_revoked()


def child_failure(result):
    # Only a fixed stage, one allow-listed check name or a PostgreSQL error code can leave this process.
    if result.returncode == 2:
        return "invalid Stand input"
    if result.returncode != 1:
        return "child process"
    match = re.fullmatch(r"Busy court failed at ([^()\n]+) \(([^()\n]+)\)\n?", result.stderr)
    if not match:
        return "unclassified observation"
    stage, reason = match.groups()
    if stage not in {
            "start", "private socket", "temporary directory", "exact schema versions", "temporary roles",
            "catalog", "c1-persistent-read", "c1-persistent-read-fixture", "c2-persistent-write",
            "c2-persistent-write-fixture", "c3-receipt", "c7-move-effects", "d2-joined-session",
            "d6b2-holder-enrollment", "read profile", "ACL and native constraints",
            "rollback-only drift controls before enabling LOGIN", "separate physical actors",
            "bind synthetic scopes"}:
        stage = "measurement"
    if reason not in {
            "cluster identity", "temporary cluster", "private socket directory", "migration history", "invalid grants",
            "undetected profile change", "unexpected direct permission", "read-only scope",
            "backend identity", "initial lease", "scalar", "unexpected decision", "assigned XID",
            "live locks", "LOCAL residue", "post-rollback state", "TimeoutException",
            "OperationCanceledException", "NpgsqlException", "InvalidOperationException",
            "FileNotFoundException", "InvalidCastException"} and not re.fullmatch(r"[0-9A-Z]{5}/[0-9]{1,6}", reason):
        reason = "check failed"
    return stage + " (" + reason + ")"


def observe(db):
    marker = cluster_marker(db)
    migrate(db)
    require(cluster_marker(db) == marker, "Busy cluster changed after migration.")
    print("Busy court PG18: Stand migrator closed. Checking read profile.", flush=True)
    result = subprocess.run(
        ["dotnet", SCHEDULE_READ_PROBE, "--busy-court-migrated", db.socket],
        cwd=ROOT, env=db.env, input=db.owner_password + "\n",
        capture_output=True, text=True, timeout=55)
    if result.returncode:
        print("Busy court PG18: " + child_failure(result), file=sys.stderr, flush=True)
        raise RuntimeError("Busy observation failed on migrated Stand.")
    check_report(result.stdout, migrated=True)
    print("Busy court PG18: read profile closed. Checking teardown.", flush=True)
    require(cluster_marker(db) == marker, "Busy cluster changed during observation.")
    db.assert_migrator_revoked()
    # Check closed roles and no remaining reader backend independently after the child exited.
    verify = (ROOT / "tests/stand-busy-observer/verify.sql").read_text(encoding="utf-8")
    require(db.bootstrap_sql(verify) == "t", "Busy roles or native constraints changed.")


def run():
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
        location = Path(folder)
        db = Database(Path("/usr/lib/postgresql/18/bin"), location, clean_env())
        db.initialize()
        with db.start():
            observe(db)
    require(not location.exists(), "Busy cluster remained after shutdown.")


def interrupted(_signal, _frame):
    raise KeyboardInterrupt


def main():
    if (len(sys.argv) != 1 or sys.platform != "linux" or os.geteuid() == 0
            or not MIGRATOR.is_file() or not SCHEDULE_READ_PROBE.is_file()):
        raise SystemExit("Requires non-root Linux, PG18 and Release Stand assemblies. No arguments.")
    signal.signal(signal.SIGTERM, interrupted)
    try:
        run()
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        # Never pass child output, database diagnostics or process arguments to the runner log.
        raise SystemExit(f"Busy PG18 Stand failed ({type(error).__name__}).") from None
    print("Busy court PG18: EF baseline and eight schema versions, 12 cells, 3 Busy, 9 Unavailable.")
    print("54 reads: 46 verified tenant waits, 3 late expiries during graph waits, 5 initial denials.")
    print("Native D5, D2/Hold denial, no assigned XID, images unchanged. ACL rechecked. Cluster removed.")


if __name__ == "__main__":
    main()
