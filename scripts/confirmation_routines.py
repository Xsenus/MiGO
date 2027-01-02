"""PG18 restore inventories for direct D4 and the D5 price/availability profile."""

from joined_routines import (
    AFTER_INSERT, BEFORE_UPDATE, COMMON, REVISIONS, REVOCATION, REVOKE, SESSIONS,
    inventory, routine, trigger,
)

BEFORE_DELETE = 1 | 2 | 8
BEFORE_CHANGE = BEFORE_UPDATE | BEFORE_DELETE
BEFORE_WRITE = BEFORE_CHANGE | 4
IMMUTABLE = "migo_booking.reject_existing_change"
PUBLISHED = "migo_d5_availability.protect_published"
RECORD = "migo_d4_effect.record_confirm"
GUARD = "migo_d5_reader_guard"


CONFIRM = (
    routine(IMMUTABLE, "e0a8b1754ba3e3658c6689f6059bae848eb5efab06579cea8981d3221ec062bc"),
    routine(RECORD, "aed1ae152e0eb214439ced233ef871631982d200421c7d167e2520d320dff6bd",
            definer=True, owner="migo_d4_recorder"),
)
CONFIRM_BINDINGS = (
    trigger("migo_booking.booking_snapshot", "d3_immutable", IMMUTABLE, events=BEFORE_CHANGE),
    trigger("migo_booking.snapshot_requirement", "d3_immutable", IMMUTABLE, events=BEFORE_CHANGE),
    trigger("migo_d4_confirm.venue_permission", "d4_revoke_only", REVOCATION),
    trigger("migo_d4_confirm.venue_permission", "d4_keep_permission_history", IMMUTABLE, events=BEFORE_DELETE),
    trigger("migo_d4_confirm.receipt", "d4_receipt_immutable", IMMUTABLE, events=BEFORE_CHANGE),
    trigger("migo_d4_confirm.receipt", "d4_record_confirm", RECORD, events=AFTER_INSERT),
    trigger("migo_d4_effect.audit_transition", "d4_immutable", IMMUTABLE, events=BEFORE_CHANGE),
    trigger("migo_d4_effect.outbox_event", "d4_immutable", IMMUTABLE, events=BEFORE_CHANGE),
)
DIRECT_ONLY = (
    trigger("migo_booking.booking", "d3_immutable", IMMUTABLE, events=BEFORE_CHANGE),
    trigger("migo_booking.allocation", "d3_immutable", IMMUTABLE, events=BEFORE_CHANGE),
)

# D5 also applies Hold, Promotion and Holder. The promotion migration replaces
# both Hold bodies, and the original D3 triggers on booking and allocation are gone.
AVAILABILITY = (
    routine(PUBLISHED, "ed49301e4ea0355b2e10f9950e250fa11cb29aef8b51c2225b68f782b41e73a5"),
    routine("migo_booking.guard_hold_booking",
            "567c80f6c7b303abdd8778b841db736cba1a842361092e230e38672c81c7cf31"),
    routine("migo_booking.guard_hold_allocation",
            "0e4aa14c0eaa871c8d7a872d316009291af2d9f359a80cda5d9f59f945524ccc"),
    routine("migo_booking.guard_hold_holder",
            "2d7129c7ca857e0265c59e7bbdf7eaf5419df6be0ccd4b32f95396e970d3f36d"),
    routine("migo_d5_bridge.read_occupancy",
            "6f1800cca25cb4fb97b0c1980ff0d80067894c9db7e76b8cc705f406e621a380",
            result="record", owner=GUARD, definer=True,
            arguments="p_resource uuid, p_window tstzrange, p_take integer, p_revision bigint, "
                      "p_admission uuid, p_permission uuid, p_session uuid",
            outputs=(("venue_id", "uuid"), ("starts_at", "timestamp with time zone"),
                     ("ends_at", "timestamp with time zone"), ("state", "text"))),
    routine("migo_d5_bridge.matches_placement",
            "a37c641154e5c2fec6de51b1fbc28e73bc4ff7d0f3acf31361d32180029a239b",
            result="boolean", owner=GUARD, definer=True, language="sql",
            arguments="p_court uuid, p_coach uuid, p_admission uuid, p_permission uuid, p_session uuid"),
)
AVAILABILITY_BINDINGS = (
    trigger("migo_booking.booking", "d6_guard_booking", "migo_booking.guard_hold_booking", events=BEFORE_WRITE),
    trigger("migo_booking.allocation", "d6_guard_allocation", "migo_booking.guard_hold_allocation",
            events=BEFORE_CHANGE),
    trigger("migo_booking.booking", "d6_00_hold_holder", "migo_booking.guard_hold_holder", events=BEFORE_UPDATE | 4),
    trigger("migo_d5_availability.edition", "d5_immutable", PUBLISHED, events=BEFORE_CHANGE),
    trigger("migo_d5_availability.publication", "d5_immutable", PUBLISHED, events=BEFORE_CHANGE),
    trigger("migo_d5_availability.resource_scope", "d5_immutable", PUBLISHED, events=BEFORE_WRITE),
    trigger("migo_d5_availability.effective_window", "d5_immutable", PUBLISHED, events=BEFORE_WRITE),
    trigger("migo_d5_availability.service_price", "d5_price_immutable", IMMUTABLE, events=BEFORE_CHANGE),
)


def confirmation_metadata(*, availability):
    functions = COMMON + SESSIONS + CONFIRM + (AVAILABILITY if availability else ())
    bindings = REVISIONS + REVOKE + CONFIRM_BINDINGS + (AVAILABILITY_BINDINGS if availability else DIRECT_ONLY)
    return inventory(functions, bindings)
