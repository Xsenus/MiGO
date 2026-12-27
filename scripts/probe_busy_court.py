"""One disposable local Busy fixture. No endpoint, credentials or demand on the command line."""
import os
import subprocess
import sys

from busy_observer import NativePair, Observation, check_matrix
from check_catalog import SCHEDULE_READ_PROBE
from run_stand import ROOT, clean_env


def main():
    if os.name != "nt" or len(sys.argv) != 1 or not SCHEDULE_READ_PROBE.is_file():
        raise SystemExit("Windows, PostgreSQL 18 tools and the Release schedule-read build are required.")
    result = subprocess.run(["dotnet", SCHEDULE_READ_PROBE, "--busy-court"], cwd=ROOT, env=clean_env(),
                            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True, check=True)
    lines = result.stdout.splitlines()
    if not lines or lines.pop() != "Busy court: closed":
        raise RuntimeError("Missing teardown evidence")
    if not lines or lines[-1] != "Measured 50 43 3 4":
        raise RuntimeError("Incomplete measured reads or wait evidence")
    lines.pop()
    native, observed = [], []
    for line in lines:
        tag, phase, reader, count, decision, identity, answer = line.split()
        if tag != "Cell" or decision not in ("Occupied", "Eligible"):
            raise RuntimeError("Unexpected independent court observation")
        native.append(NativePair(phase, reader, int(count), decision == "Occupied"))
        observed.append(Observation(phase, reader, identity, answer))
    check_matrix({"A1": "migo_busy_a1", "A2": "migo_busy_a2", "B": "migo_busy_b"}, native, observed)
    print("Busy court PG18: 12 independent cells, 3 Busy, 9 Unavailable. Native D5 and effective ACL checked.")
    print("50 reads: 43 verified tenant waits, 3 late expiries during graph waits, 4 initial denials.")
    print("Expiry, revoke, D2/Hold denial, policy controls, no assigned XID, images unchanged. Cluster closed.")


if __name__ == "__main__":
    main()
