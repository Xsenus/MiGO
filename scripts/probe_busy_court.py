"""One disposable local Busy fixture. No endpoint, credentials or demand on the command line."""
import os
import subprocess
import sys

from busy_observer import NativePair, Observation, check_matrix
from check_catalog import SCHEDULE_READ_PROBE
from run_stand import ROOT, clean_env


def check_report(stdout, *, migrated=False):
    """Validate the complete fixture transcript without including input fields in diagnostics."""
    lines = stdout.replace("\r\n", "\n").removesuffix("\n").split("\n")
    footer = "Busy court: profile closed" if migrated else "Busy court: closed"
    if len(lines) != 14 or lines[-1] != footer:
        raise RuntimeError("Missing complete report or teardown evidence")
    if lines[-2] != "Measured 54 46 3 5":
        raise RuntimeError("Incomplete measured reads or wait evidence")
    native, observed = [], []
    cells = ((phase, reader) for phase in ("no-pair", "only-A2", "only-B", "only-A1")
             for reader in ("A1", "A2", "B"))
    for line, cell in zip(lines[:-2], cells, strict=True):
        fields = line.split(" ")
        if len(fields) != 7:
            raise RuntimeError("Unexpected court observation fields")
        tag, phase, reader, count, decision, identity, answer = fields
        if (tag != "Cell" or (phase, reader) != cell or count not in ("0", "1")
                or decision not in ("Occupied", "Eligible")):
            raise RuntimeError("Unexpected independent court observation")
        native.append(NativePair(phase, reader, int(count), decision == "Occupied"))
        observed.append(Observation(phase, reader, identity, answer))
    check_matrix({"A1": "migo_busy_a1", "A2": "migo_busy_a2", "B": "migo_busy_b"}, native, observed)


def main():
    if os.name != "nt" or len(sys.argv) != 1 or not SCHEDULE_READ_PROBE.is_file():
        raise SystemExit("Windows, PostgreSQL 18 tools and the Release schedule-read build are required.")
    result = subprocess.run(["dotnet", SCHEDULE_READ_PROBE, "--busy-court"], cwd=ROOT, env=clean_env(),
                            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True, check=True)
    check_report(result.stdout)
    print("Busy court PG18: 12 independent cells, 3 Busy, 9 Unavailable. Native D5 and effective ACL checked.")
    print("54 reads: 46 verified tenant waits, 3 late expiries during graph waits, 5 initial denials.")
    print("Expiry, revoke, D2/Hold denial, policy controls, no assigned XID, images unchanged. Cluster closed.")


if __name__ == "__main__":
    main()
