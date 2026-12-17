"""Two sealed Stand profiles share SQL, not identities, schema, settings or runtime grants."""
from run_stand import ROOT

PROFILE_SQL = ROOT / "infra/stand/enrolled-hold-availability.sql.in"


def render(*, prepare=False):
    # Only these two compile-time fixture profiles; never render arbitrary role names or request input.
    profile, read_only = ("d6b4", "off") if prepare else ("d6b3", "on")
    template = PROFILE_SQL.read_text(encoding="utf-8")
    return (template.replace("@profile@", profile).replace("@read_only@", read_only)
            .replace("@gate_label@", profile.upper()))


def signatures(*, prepare=False):
    prefix = "migo_d6b4_gate" if prepare else "migo_d6b3_gate"
    return (f"{prefix}.held_windows()", f"{prefix}.read_exact_occupancy(text,bigint,integer)")
