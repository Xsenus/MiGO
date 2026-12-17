"""Sealed Stand profiles share SQL, not identities, schema, settings or runtime grants."""
from run_stand import ROOT

PROFILE_SQL = ROOT / "infra/stand/enrolled-hold-availability.sql.in"


def render(*, prepare=False, execute=False):
    # Only these compile-time profiles; never render role names or request input.
    profile, read_only = _profile(prepare, execute)
    template = PROFILE_SQL.read_text(encoding="utf-8")
    return (template.replace("@profile@", profile).replace("@read_only@", read_only)
            .replace("@gate_label@", profile.upper()))


def signatures(*, prepare=False, execute=False):
    prefix = f"migo_{_profile(prepare, execute)[0]}_gate"
    return (f"{prefix}.held_windows()", f"{prefix}.read_exact_occupancy(text,bigint,integer)")


def _profile(prepare, execute):
    if prepare and execute:
        raise ValueError("Нужен ровно один закрытый Stand режим.")
    return ("d6b4b","off") if execute else ("d6b4","off") if prepare else ("d6b3","on")
