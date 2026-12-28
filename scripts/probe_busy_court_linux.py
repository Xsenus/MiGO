"""Read the same synthetic court matrix on a private PG18 Stand after the EF migrations."""
import os
from pathlib import Path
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


def observe(db):
    marker = cluster_marker(db)
    migrate(db)
    require(cluster_marker(db) == marker, "Busy cluster changed after migration.")
    print("Busy court PG18: Stand migrator closed. Checking read profile.", flush=True)
    result = subprocess.run(
        ["dotnet", SCHEDULE_READ_PROBE, "--busy-court-migrated", db.socket],
        cwd=ROOT, env=db.env, input=db.owner_password + "\n",
        capture_output=True, text=True, timeout=55)
    require(result.returncode == 0, "Busy observation failed on migrated Stand.")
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
