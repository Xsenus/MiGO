"""Offline observer-side acceptance for the fixed Busy scopes; not a runtime adapter."""

from collections.abc import Iterable, Mapping
from dataclasses import dataclass


# Every row is a separate fixture image, not three conflicting live allocations.
READERS = ("A1", "A2", "B")
PLACED = {"only-A1": "A1", "only-A2": "A2", "only-B": "B", "no-pair": None}
CELLS = frozenset((phase, reader) for phase in PLACED for reader in READERS)


@dataclass(frozen=True)
class NativePair:
    """Independent observer on the requested local court, not an adapter count."""

    phase: str
    reader: str
    exact_live_pairs: int
    court_occupied: bool


@dataclass(frozen=True)
class Observation:
    """Reader/phase from the harness, SESSION_USER from its lease, result from adapter."""

    phase: str
    reader: str
    session_user: str
    result: str


class MatrixError(ValueError):
    """No raw server output, credentials, booking identifiers or payload in messages."""


def check_matrix(
    logins: Mapping[str, str],
    native: Iterable[NativePair],
    observed: Iterable[Observation],
) -> None:
    """Validate exactly one independent baseline and measured reply per cell.

    This is not authentication. The fixture controller must obtain all three
    inputs independently from the sources in the protocol, never from a report
    supplied by the adapter. A valid report cannot authorize a write or retry.
    """
    bindings = dict(logins)  # Pin setup metadata before consuming either observation stream.
    if set(bindings) != set(READERS) or any(
        type(value) is not str or not value or value.strip() != value for value in bindings.values()
    ) or len(set(bindings.values())) != len(READERS):
        raise MatrixError("invalid fixed reader bindings")

    verified = set()
    for row in native:
        key = row.phase, row.reader
        if key not in CELLS or key in verified:
            raise MatrixError("unexpected or repeated native baseline")
        occupied = PLACED[row.phase] == row.reader
        if type(row.exact_live_pairs) is not int or row.exact_live_pairs != int(occupied):
            raise MatrixError("native exact-pair count disagrees with prepared fixture")
        if type(row.court_occupied) is not bool or (occupied and not row.court_occupied):
            raise MatrixError("missing native court occupancy evidence")
        verified.add(key)

    if verified != CELLS:
        raise MatrixError("incomplete native baseline")

    seen = set()
    for probe in observed:
        key = probe.phase, probe.reader
        if key not in CELLS or key in seen:
            raise MatrixError("unexpected or repeated reader observation")
        if type(probe.session_user) is not str or probe.session_user != bindings[probe.reader]:
            raise MatrixError("observed identity does not match the selected credential")
        expected = "Busy" if PLACED[probe.phase] == probe.reader else "Unavailable"
        if type(probe.result) is not str or probe.result != expected:
            raise MatrixError("unexpected reply for the prepared cell")
        seen.add(key)

    if seen != CELLS:
        raise MatrixError("incomplete reader observations")
