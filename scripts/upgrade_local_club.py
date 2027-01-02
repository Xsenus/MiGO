"""Copy a trusted, stopped synthetic LocalClub 2, 3, 4 or 5 to a new private folder."""
import argparse
from hashlib import sha256
import hmac
import json
import os
from pathlib import Path
import secrets
import shutil
import stat
import subprocess
import tempfile
from types import SimpleNamespace
from uuid import UUID

from club_state import CHANNEL_FORMAT, CHANNEL_PASSWORDS, FORMAT, installation, link_tag, private_file, reopen
from run_local_club import ROOT, clean_environment, run

SQL = ROOT / "infra/local-club"


class FinanceCopyRefused(ValueError):
    """The source must match one of the known report and refund pairs."""


class OwnerDecisionsCopyRefused(ValueError):
    """A recognized D2 decision history and owner receipt summary are required."""


class RefundReportCopyRefused(ValueError):
    """The copy requires D2, receipt detail and the checked refund ledger."""


class RefundCopyRefused(ValueError):
    """The copy must have the recognized partial-refund ledger with its original grants."""


class NoticeCopyRefused(ValueError):
    """The copy requires the original D2 inbox without manual recovery."""


class NoticeFilterCopyRefused(ValueError):
    """The copy requires the original D2 recovery module without filters."""


class InboxMatchCopyRefused(ValueError):
    """Only upgrade the original scoped LocalClub simulator and dispatcher."""


class DisputeCopyRefused(ValueError):
    """A previous D2 club with history and a supported receipt ledger is required."""


class CustomerHistoryRefused(ValueError):
    pass


class DisputeMovesRefused(ValueError):
    """Only update a recognized pre-transfer dispute evidence function."""


class OwnerSummaryRefused(ValueError):
    """The stopped copy lacks the expected report versions or their policies."""


class JournalCopyRefused(ValueError):
    """The copy needs a known owner summary and the original payment journal."""


class PageCopyRefused(ValueError):
    """The copy needs a known payment journal without paging."""


class CashCopyRefused(ValueError):
    """The copy needs the known source for the selected receipt upgrade."""


class CashRowsChanged(ValueError):
    """The copy cannot reconcile the original orders and refund parts."""


class IssuePageRefused(ValueError):
    """The copy requires a recognized preview-only issue journal."""


class IssueHistoryChanged(ValueError):
    """The copied journal disagrees with the original payment evidence."""


class SeatCopyRefused(ValueError):
    """The source must have a known, complete report set with the old seat query."""


class SeatRowsChanged(ValueError):
    """The trusted report returned different seat data after the change."""


class CoachCopyRefused(ValueError):
    """A known source or quote mismatch, without exposing SQL or customer details."""


class StaffAlreadyCurrent(ValueError):
    """The copy needs no additional staff modules."""


def plain(path):
    info = path.lstat()
    if (getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or not (stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode) and info.st_nlink == 1)):
        raise ValueError("Expected private files and folders without links")


def check_private_path(path):
    if not path.is_absolute() or ".." in path.parts or path.resolve().is_relative_to(ROOT):
        raise ValueError("Use private absolute paths outside this repository")
    for parent in reversed(path.parents):
        plain(parent)
        if (parent / ".git").exists():
            raise ValueError("Keep the club outside version control")


def check_paths(source, destination):
    check_private_path(source)
    check_private_path(destination)
    plain(source)
    if os.path.lexists(destination) or destination.resolve().is_relative_to(source.resolve()):
        raise ValueError("Choose a new folder outside the source")


def check_cluster(db):
    plain(db)
    plain(db / "pg_tblspc")
    if any(os.path.lexists(db / name) for name in (
            "postmaster.pid", "standby.signal", "recovery.signal", "backup_label", "tablespace_map"
    )) or any((db / "pg_tblspc").iterdir()):
        raise ValueError("Only a stopped, standalone PostgreSQL cluster is supported")
    for folder, dirs, files in os.walk(db, onerror=raise_walk_error):
        for name in dirs + files:
            plain(Path(folder) / name)


def raise_walk_error(error):
    raise error


def check_settings(db):
    # Only use a trusted installation with stock initdb files. In particular
    # never follow a data_directory setting back to the original installation.
    def settings(name):
        return [s.strip() for s in (db / name).read_text(encoding="utf-8").splitlines()
                if s.strip() and not s.lstrip().startswith("#")]

    defaults = {"max_connections", "shared_buffers", "dynamic_shared_memory_type", "max_wal_size",
                "min_wal_size", "log_file_mode", "log_timezone", "autovacuum_worker_slots",
                "datestyle", "timezone", "lc_messages", "lc_monetary", "lc_numeric", "lc_time",
                "default_text_search_config", "unix_socket_directories", "port"}
    rules = [line.split() for line in settings("pg_hba.conf")]
    if (settings("postgresql.auto.conf") or not rules
            or any(line.split("=")[0].strip() not in defaults for line in settings("postgresql.conf"))
            or any(parts[0] not in ("host", "local") or parts[-1] != "scram-sha-256"
                   or len(parts) != (5 if parts[0] == "host" else 4) for parts in rules)):
        raise ValueError("Expected unmodified launcher configuration")


def route(accounts, channels, login_settings=False, device_format=None, reissue_format=None, recovery=False,
          staff_format=None, pay_format=None, statement_format=None, history_format=None,
          finance_format=None, summary_format=None, legacy_format=None, journal_format=None, page_format=None,
          complete_format=None, seat_format=None, issue_format=None, cash_format=None, review_format=None,
          owner_cash_format=None, owner_orders_format=None, dispute_format=None, notice_format=None, refund_format=None,
          refund_report_format=None, owner_decisions_format=None, notice_filter_format=None, owner_cases_format=None,
          inbox_match_format=None, dispute_moves_format=None, customer_history_format=None):
    additions = [v for v in (device_format, reissue_format, staff_format, pay_format, statement_format, history_format,
                             finance_format, summary_format, legacy_format, journal_format, page_format,
                             complete_format, seat_format, issue_format, cash_format, review_format, owner_cash_format,
                             owner_orders_format, dispute_format, notice_format, refund_format, refund_report_format,
                             owner_decisions_format, notice_filter_format, owner_cases_format, inbox_match_format,
                             dispute_moves_format, customer_history_format,
                             5 if recovery else None,
                             5 if login_settings else None) if v is not None]
    if additions:
        if accounts or channels or len(additions) != 1 or additions[0] not in (3, 5):
            raise ValueError("Use one same-format option alone for LocalClub 3 or 5")
        return additions[0], additions[0]
    if accounts:
        return 2, 5 if channels else 3
    return (3, 5) if channels else (4, 5)


def statement_upgrade():
    # Keep one SQL implementation for new installations and upgrades. Extract just
    # the projection, before the separate ownership and grant statements.
    source = (SQL / "coach-pay.sql").read_text(encoding="utf-8")
    start = "CREATE FUNCTION club.coach_lessons("
    end = "ALTER FUNCTION club.coach_lessons("
    if source.count(start) != 1 or source.count(end) != 1:
        raise ValueError("Missing coach projection")
    function = source.split(start)[1].split(end)[0].strip()
    if function.count("$$") != 2 or not function.endswith("$$;"):
        raise ValueError("Invalid coach projection")
    body = function.split("$$")[1]
    sql = (SQL / "upgrade-coach-statement.sql").read_text(encoding="utf-8")
    sql = sql.replace("-- include coach-lessons.sql", "CREATE OR REPLACE FUNCTION club.coach_lessons(" + function)
    return sql.replace("@projection@", sha256(body.encode("utf-8")).hexdigest())


def seat_game_facts(definition, *, previous):
    """Keep the per-game extraction change reversible for each historical signature."""
    changes = (
        ("    WITH games AS MATERIALIZED (", "    WITH games AS ("),
        ("g.roster,e.status,\n               g.roster->'Terms' AS terms,g.roster->>'Phase' AS phase\n        FROM club.game",
         "g.roster,e.status FROM club.game"),
        ("g.terms @>", "g.roster->'Terms' @>"),
        ("g.phase='cancelled'", "g.roster->>'Phase'='cancelled'"),
    )
    for new, old in changes:
        source, target = (new, old) if previous else (old, new)
        if definition.count(source) != (2 if new == "g.terms @>" else 1):
            raise ValueError("Unexpected game facts in the seat projection")
        definition = definition.replace(source, target)
    return definition


def previous_seat_input(definition):
    return seat_game_facts(definition, previous=True)


def prior_page(definition):
    """Return the earlier seekable inputs, without whole-period support."""
    limit = "LIMIT CASE WHEN whole_period AND club.actor()='owner' THEN NULL ELSE 501 END"
    option = ", whole_period boolean DEFAULT false)"
    if definition.count(limit) != 1 or definition.count(option) != 1:
        raise ValueError("Unexpected complete summary projection")
    if "after_seat bigint" in definition:
        definition = previous_seat_input(definition)
    return definition.replace(limit, "LIMIT 501").replace(option, ")")


def prior_review(name, definition):
    """Keep the original four-argument bodies byte-identical on the existing copy paths."""
    if name not in ("booking_review_rows", "seat_review_rows"):
        return definition
    definition = prior_page(definition)
    if name == "booking_review_rows":
        changes = (
            (", after_ref bigint DEFAULT 0)", ")"),
            ("          AND (e.starts,e.number) > (first_slot,after_ref)\n", ""),
            ("ORDER BY e.starts,e.number LIMIT 501", "ORDER BY e.starts,e.id LIMIT 501"),
            ("ORDER BY e.starts,e.number\n$$;", "ORDER BY e.starts,e.id\n$$;"),
        )
    else:
        changes = (
            (", after_ref bigint DEFAULT 0, after_seat bigint DEFAULT 0)", ")"),
            ("            AND (g.starts,e.number) >= (first_slot,after_ref)\n", ""),
            (",\n               row_number() OVER (PARTITION BY game_id ORDER BY r.idx NULLS LAST,seat_id) AS ordinal", ""),
            ("h.ordinal, diagnosis.reason", "row_number() OVER (PARTITION BY g.id ORDER BY h.idx NULLS LAST,h.seat_id), diagnosis.reason"),
            ("    WHERE (g.starts,g.number,h.ordinal) > (first_slot,after_ref,after_seat)\n", ""),
            ("ORDER BY g.starts,g.number,h.ordinal LIMIT 501", "ORDER BY g.starts,g.number,7 LIMIT 501"),
        )
    for current, previous in changes:
        if definition.count(current) != 1:
            raise ValueError("Unexpected paginated report definition")
        definition = definition.replace(current, previous)
    return definition


def finance_definition(filename, name):
    source = (SQL / filename).read_text(encoding="utf-8")
    # Seven-column installations keep a self-contained, finance-only function.
    # Never install the owner projection or any new privilege on this path.
    origin = "booking_review_rows" if name == "reconciliation" else name
    definition = report_definition(source, origin)
    if name == "reconciliation":
        for expanded, original in (("SECURITY INVOKER", "SECURITY DEFINER"),
                                   ("club.actor() IN ('owner','finance')", "club.actor()='finance'"),
                                   ("provider text, reason text, entry_key uuid)", "provider text)"),
                                   ("e.provider, diagnosis.reason, e.id\n", "e.provider\n")):
            if definition.count(expanded) != 1:
                raise ValueError("Unexpected finance projection")
            definition = definition.replace(expanded, original)
    return "CREATE OR REPLACE FUNCTION club." + name + "(" + definition


def finance_upgrade(*, legacy=False):
    sql = (SQL / "upgrade-finance.sql").read_text(encoding="utf-8")
    for filename, name in (("reports.sql", "reconciliation"), ("notices.sql", "simulate_refunds")):
        ddl = finance_definition(filename, name)
        body = "\n".join(line for line in ddl.splitlines() if line.strip()).split("$$")[1]
        sql = sql.replace("-- include " + name + ".sql", ddl)
        sql = sql.replace("@" + name + "@", sha256(body.encode("utf-8")).hexdigest())
    return sql.replace("@legacy@", "true" if legacy else "false")


def report_definition(source, name, *, paged=False):
    """Extract one SQL function, excluding its ownership and grants."""
    start = f"CREATE FUNCTION club.{name}("
    if source.count(start) != 1:
        raise ValueError("Missing report function")
    definition, end, _ = source.split(start)[1].partition("$$;")
    if not end or definition.count("$$") != 1:
        raise ValueError("Invalid report function")
    return definition + end if paged else prior_review(name, definition + end)


def private_report(name, definition, extra=""):
    signature = f"FUNCTION club.{name}(int,int,timestamptz,timestamptz{extra})"
    return [f"CREATE FUNCTION club.{name}(" + definition, f"ALTER {signature} OWNER TO club_reports;",
            f"REVOKE ALL ON {signature} FROM PUBLIC,club_runtime;"]


def owner_summary_upgrade(*, legacy=False):
    # Keep the six existing policy identities. Only the predicate comes
    # from the matching fresh-install policy, never its target or roles.
    rules, functions = [], []
    for filename, names, policies in (
        ("reports.sql", ("booking_review_rows", "reconciliation"),
         (("report_ack", "refund_ack"), ("report_event", "receipt"))),
        ("play.sql", ("seat_review_rows", "seat_reconciliation", "review_totals"),
         (("report_game", "game"), ("report_log", "play_log"), ("report_refund", "game_refund"),
          ("report_seat_ack", "game_refund_ack"))),
    ):
        source = (SQL / filename).read_text(encoding="utf-8")
        for policy, table in policies:
            target = f"POLICY {policy} ON club.{table}"
            start = f"CREATE {target} FOR SELECT TO club_reports\n    USING "
            if source.count(start) != 1:
                raise ValueError("Missing summary policy")
            predicate, end, _ = source.split(start)[1].partition(";")
            if not end or "\n" in predicate or "club.actor() IN ('owner','finance')" not in predicate:
                raise ValueError("Invalid summary policy")
            rules.append(f"ALTER {target} USING {predicate};")
        for name in names:
            definition = report_definition(source, name)
            if name in ("reconciliation", "seat_reconciliation"):
                if legacy:
                    continue  # The 7/8-column wrappers are defined together below.
                # The public finance projections retain signatures, owners and ACLs.
                functions.append(f"CREATE OR REPLACE FUNCTION club.{name}(" + definition)
                continue
            functions.extend(private_report(name, definition))
            if name == "review_totals":
                functions.append("GRANT EXECUTE ON FUNCTION club.review_totals(int,int,timestamptz,timestamptz) TO club_runtime;")
    if legacy:
        functions.append((SQL / "legacy-reports.sql").read_text(encoding="utf-8"))
    sql = (SQL / "upgrade-owner-summary.sql").read_text(encoding="utf-8")
    sql = sql.replace("@legacy@", "true" if legacy else "false")
    sql = sql.replace("-- include report-policies.sql", "\n".join(rules))
    return sql.replace("-- include report-functions.sql", "\n".join(functions))


def checked_report_template(filename, *, complete=False, check_versions=True):
    sql = (SQL / filename).read_text(encoding="utf-8")
    checks = (SQL / "report-source.sql").read_text(encoding="utf-8").rstrip()
    if sql.count("-- include report-source.sql") != 1 or not checks:
        raise ValueError("Missing report checks")
    paged = (SQL / "paged-reports.sql").read_text(encoding="utf-8") if complete else ""
    versions = "" if not check_versions else (SQL / "report-versions.sql").read_text(encoding="utf-8")
    versions = versions.replace("@before_legacy@", paged).replace("@after_legacy@", "    END IF;" if complete else "")
    if checks.count("-- include report-versions.sql") != 1 or (check_versions and not versions.strip()):
        raise ValueError("Missing report versions")
    checks = checks.replace("-- include report-versions.sql", versions.rstrip())
    return sql.replace("-- include report-source.sql", checks)


def seat_upgrade():
    """Only packaged function definitions are executable. Match exact input shapes first."""
    sql = checked_report_template("upgrade-seat-reports.sql", check_versions=False)
    full = report_definition((SQL / "play.sql").read_text(encoding="utf-8"), "seat_review_rows", paged=True)
    keyed = prior_review("seat_review_rows", full)
    plain = keyed.replace(", entry_key uuid, item_key uuid)", ")").replace(
        "diagnosis.reason,g.id,h.seat_id", "diagnosis.reason")

    def fingerprint(definition):
        return sha256(definition.split("$$")[1].encode("utf-8")).hexdigest()

    # Pre-journal, keyed, paged, and complete-period projections. Older
    # copies can have a separate helper for each generation of callers.
    variants = []
    for arity, old in ((4, plain), (4, keyed), (6, prior_page(full)), (7, previous_seat_input(full))):
        new = seat_game_facts(old, previous=False)
        if previous_seat_input(new) != old or "$input$" in new:
            raise ValueError("Unexpected seat input")
        variants.append(f"({arity},'{fingerprint(old)}','{fingerprint(new)}',$input${new}$input$)")
    return sql.replace("-- include seat-variants.sql", ",\n".join(variants))


def page_upgrade(*, complete=False):
    # Keep earlier functions, signatures and grants. Already paged clubs
    # need only private period inputs and the owner's count projection.
    variant = "period" if complete else "page"
    page = (SQL / "finance-page.sql").read_text(encoding="utf-8")
    totals = (SQL / "complete-review.sql").read_text(encoding="utf-8")
    sql = checked_report_template("upgrade-finance-page.sql", complete=complete)
    if complete:
        preflight = (SQL / "paged-source.sql").read_text(encoding="utf-8")
        index = ""
    else:
        preflight = """    IF to_regclass('club.entry_report_page') IS NOT NULL OR EXISTS (
        SELECT FROM pg_proc WHERE pronamespace='club'::regnamespace
          AND proname IN ('finance_page','booking_page_rows','seat_page_rows'))
    THEN RAISE EXCEPTION 'Expected unpaged LocalClub journal'; END IF;"""
        index = "CREATE UNIQUE INDEX entry_report_page ON club.entry(tenant,venue,starts,number);"
    sql = sql.replace("-- include page-source.sql", preflight).replace("-- include page-index.sql", index)
    sql = sql.replace("@variant@", variant)
    helpers = []
    for filename, stem, extra in (("reports.sql", "booking", ",bigint"), ("play.sql", "seat", ",bigint,bigint")):
        old, new = f"{stem}_review_rows", f"{stem}_{variant}_rows"
        source = (SQL / filename).read_text(encoding="utf-8")
        current = report_definition(source, old, paged=True)
        if (page.count(f"club.{old}(") != 1 or totals.count(f"club.{old}(") != 1
                or "after_ref bigint" not in current or "whole_period boolean" not in current):
            raise ValueError("Unexpected page input")
        helpers.extend(private_report(new, current, extra + ",boolean"))
        totals = totals.replace(f"club.{old}(", f"club.{new}(")
        page = page.replace(f"club.{old}(", f"club.{new}(")
        # Compare every row of the club week against the pre-page rules.
        # The previous booking query caps entries before receipt lookups.
        # Seat numbering must still run over the whole historical roster.
        reference = prior_review(old, current).split("$$")[1]
        if reference.count("LIMIT 501") != 1:
            raise ValueError("Unexpected reference query")
        sql = sql.replace(f"-- include reference-{stem}.sql", reference.replace(" LIMIT 501", "").strip())
    sql = sql.replace("-- include page-rows.sql", "\n".join(helpers))
    sql = sql.replace("-- include complete-review.sql", totals)
    return sql.replace("-- include finance-page.sql", "" if complete else page)


def binding_variants(extra, *others):
    """Allow the packaged definitions and their blank-line-free single-user copies."""
    bindings = []
    for file, function, role in (("d2.sql", "d2_binding", "club_tariff_guard"),
                                 ("tariffs.sql", "staff_session_ok", "club_tariff_guard"), extra, *others):
        full = (SQL / file).read_text(encoding="utf-8")
        compact = "\n".join(line for line in full.splitlines() if line.strip())
        hashes = [sha256(report_definition(source, function, paged=True).split("$$")[1].encode("utf-8")).hexdigest()
                  for source in (full, compact)]
        bindings.append(f"('{function}','{role}','{hashes[0]}','{hashes[1]}')")
    return ",\n".join(bindings)


def refund_upgrade():
    template = (SQL / "upgrade-refund-balance.sql").read_text(encoding="utf-8")
    source = (SQL / "refunds.sql").read_text(encoding="utf-8")
    if "$install$" in source or template.count("-- include checked-refunds.sql") != 1:
        raise ValueError("Invalid refund balance input")
    guard = "club.refund_ledger_ok(int,int,uuid,uuid)"
    definitions = [
        "CREATE FUNCTION club.refund_ledger_ok(" + report_definition(source, "refund_ledger_ok", paged=True),
        f"ALTER FUNCTION {guard} OWNER TO club_payments;",
        f"REVOKE ALL ON FUNCTION {guard} FROM PUBLIC,club_runtime;",
    ]
    for name in ("reserve_refund", "resolve_refund", "lock_payment"):
        definition = report_definition(source, name, paged=True)
        if definition.count("club.refund_ledger_ok(") != 1:
            raise ValueError("Missing refund ledger check")
        definitions.append(f"CREATE OR REPLACE FUNCTION club.{name}(" + definition)
    return template.replace("-- include checked-refunds.sql", "\n".join(definitions))


def notice_upgrade(*, filters_only=False):
    page = (SQL / "notice-page.sql").read_text(encoding="utf-8")
    delivery = ("channels.sql", "delivery_version", "club_directory")
    if filters_only:
        template = (SQL / "upgrade-notice-filters.sql").read_text(encoding="utf-8")
        if template.count("-- include binding-variants.sql") != 1 or template.count("-- include notice-page.sql") != 1:
            raise ValueError("Missing notice filter checks")
        bindings = binding_variants(delivery, *(("notice-review.sql", name, "club_notice_review") for name in
                                    ("notice_rights", "notice_recipient", "notice_cases", "notice_retry")))
        template = template.replace("-- include binding-variants.sql", bindings)
        return template.replace("-- include notice-page.sql", page)
    template = (SQL / "upgrade-notice-review.sql").read_text(encoding="utf-8")
    if template.count("-- include binding-variants.sql") != 1 or template.count("-- include notice-review.sql") != 1:
        raise ValueError("Missing notice review checks")
    bindings = binding_variants(delivery)
    template = template.replace("-- include binding-variants.sql", bindings)
    review = (SQL / "notice-review.sql").read_text(encoding="utf-8")
    return template.replace("-- include notice-review.sql", review + "\n" + page)


PRIOR_DISPUTE_EVIDENCE = "5867be2878b2c26817dadf80aecb5f42ac280b3362c7e8b32d5fedca3acb593f"


def customer_history_upgrade():
    """Upgrade a short or paged directory. Preserve the existing card ACL."""
    template = (SQL / "upgrade-customer-history.sql").read_text(encoding="utf-8")
    if template.count("-- include directory-readers.sql") != 1 or template.count("@prior_readers@") != 1:
        raise ValueError("Missing customer history checks")
    source = (SQL / "directory.sql").read_text(encoding="utf-8")
    definitions = []
    known = []
    for name, args in (("card_events", "int,int,text,bigint"),
                       ("card_visits", "int,int,text,timestamptz,bigint"),
                       ("customer_history", "int,int,text,text,timestamptz,bigint"),
                       ("directory_items", "int,int"), ("card_outcome", "int,int,uuid")):
        signature = f"FUNCTION club.{name}({args})"
        definition = report_definition(source, name, paged=True)
        change = "CREATE"
        if name != "card_outcome":
            digest = sha256(definition.split("$$")[1].encode()).hexdigest()
            known.append(f"(to_regprocedure('club.{name}({args})'),'{digest}')")
            change += " OR REPLACE"
        definitions.append(f"{change} FUNCTION club.{name}(" + definition)
        if name == "directory_items":
            continue
        definitions.extend([f"ALTER {signature} OWNER TO club_directory;",
                            f"REVOKE ALL ON {signature} FROM PUBLIC;"])
        if name in ("customer_history", "card_outcome"):
            definitions.append(f"GRANT EXECUTE ON {signature} TO club_runtime;")
    return template.replace("@prior_readers@", ",\n".join(known)).replace(
        "-- include directory-readers.sql", "\n".join(definitions))


def dispute_moves_upgrade():
    template = checked_report_template("upgrade-dispute-moves.sql", check_versions=False)
    if template.count("-- include move-evidence.sql") != 1 or template.count("@prior_evidence@") != 1:
        raise ValueError("Missing dispute move checks")
    source = (SQL / "dispute-decisions.sql").read_text(encoding="utf-8")
    helper = "FUNCTION club.dispute_move_version(int,int,uuid)"
    definitions = [
        "CREATE FUNCTION club.dispute_move_version(" + report_definition(source, "dispute_move_version", paged=True),
        f"ALTER {helper} OWNER TO club_reports;",
        f"REVOKE ALL ON {helper} FROM PUBLIC;",
        f"GRANT EXECUTE ON {helper} TO club_payments;",
        "CREATE OR REPLACE FUNCTION club.dispute_evidence(" + report_definition(source, "dispute_evidence", paged=True),
    ]
    return template.replace("@prior_evidence@", PRIOR_DISPUTE_EVIDENCE).replace(
        "-- include move-evidence.sql", "\n".join(definitions))


def cash_upgrade(*, existing=False, owner=False, refresh=False, disputes=False, refund_report=False,
                 owner_decisions=False, owner_cases=False):
    """Accept the original or the copied journal with earlier-event support."""
    if refresh and not owner:
        raise ValueError("Only a recognized owner summary can be refreshed")
    if owner and not existing:
        raise ValueError("Owner totals require an existing receipt summary")
    name = "upgrade-owner-cash.sql" if owner else "upgrade-cash-review.sql" if existing else "upgrade-cash.sql"
    if owner_decisions or owner_cases:
        if not existing or owner or disputes or refund_report or (owner_decisions and owner_cases):
            raise ValueError("Decision counts require a separate upgrade with existing receipts and decisions")
        name = "upgrade-owner-decisions.sql"
    if refund_report:
        if not existing or owner or disputes:
            raise ValueError("Refund details require existing receipts and a separate upgrade")
        name = "upgrade-refund-report.sql"
    if disputes:
        if not existing or owner:
            raise ValueError("Decisions require an existing receipt ledger and a separate upgrade")
        name = "upgrade-dispute-decisions.sql"
    template = checked_report_template(name, check_versions=False)
    template = template.replace("-- include cash-source.sql", (SQL / "cash-source.sql").read_text(encoding="utf-8"))
    template = template.replace("-- include check-cash-page.sql", (SQL / "check-cash-page.sql").read_text(encoding="utf-8"))
    page = (SQL / "issue-page.sql").read_text(encoding="utf-8")
    cash = (SQL / "cash-receipts.sql").read_text(encoding="utf-8")
    if page.count("_review_rows(") != 2 or cash.count("_review_rows(") != 2 or "$cash$" in cash:
        raise ValueError("Unexpected cash report input")

    def fingerprint(body):
        # The single-user copy path strips blank lines, unlike a fresh installation.
        return sha256(body.replace("\r\n", "\n").encode("utf-8")).hexdigest()

    variants = []
    for copied in (False, True):
        for file, function in (("reports.sql", "booking_review_rows"), ("play.sql", "seat_review_rows"),
                               ("issue-page.sql", "finance_issue_page")):
            source = page if file == "issue-page.sql" else (SQL / file).read_text(encoding="utf-8")
            definition = report_definition(source, function, paged=True)
            if copied:
                function = function.replace("_review_rows", "_issue_rows")
                definition = "\n".join(line for line in definition.replace("_review_rows(", "_issue_rows(").splitlines()
                                       if line.strip())
            variants.append(f"({str(copied).lower()},'{function}','{fingerprint(definition.split('$$')[1])}')")
    template = template.replace("-- include cash-variants.sql", ",\n".join(variants))
    review = (SQL / "cash-review.sql").read_text(encoding="utf-8")
    if review.count("_review_rows(") != 2 or "$cash$" in review:
        raise ValueError("Unexpected cash review input")
    if not existing:
        return template.replace("-- include cash-receipts.sql", cash + "\n" + review)

    ledger = (SQL / "cash-ledger-source.sql").read_text(encoding="utf-8")
    if template.count("-- include cash-ledger-source.sql") != 1 or ledger.count("-- include receipt-variants.sql") != 1:
        raise ValueError("Missing receipt module checks")
    template = template.replace("-- include cash-ledger-source.sql", ledger.rstrip())
    # Compact the full source just as --single does, before extracting each
    # body. In PL/pgSQL the closing delimiter can share the last line with END.
    compact_cash = "\n".join(line for line in cash.splitlines() if line.strip())
    variants = []
    for copied in (False, True):
        for function in ("cash_expected", "record_cash_event", "order_cash", "finance_cash"):
            bodies = []
            for source in (cash, compact_cash):
                body = report_definition(source, function, paged=True).split("$$")[1]
                if copied:
                    body = body.replace("_review_rows(", "_issue_rows(")
                bodies.append(fingerprint(body))
            variants.append(f"({str(copied).lower()},'{function}','{bodies[0]}','{bodies[1]}')")
    template = template.replace("-- include receipt-variants.sql", ",\n".join(variants))
    if refund_report:
        definitions = (SQL / "refund-report.sql").read_text(encoding="utf-8")
        if (definitions.count("_review_rows(") != 2 or "$details$" in definitions
                or template.count("-- include refund-report.sql") != 1):
            raise ValueError("Unexpected refund report input")
        bindings = binding_variants(("refunds.sql", "refund_ledger_ok", "club_payments"))
        template = template.replace("-- include binding-variants.sql", bindings)
        return template.replace("-- include refund-report.sql", definitions)
    if disputes or owner_decisions or owner_cases:
        definitions = (SQL / "dispute-decisions.sql").read_text(encoding="utf-8")
        totals = (SQL / "owner-decisions.sql").read_text(encoding="utf-8")
        cases = (SQL / "owner-dispute-page.sql").read_text(encoding="utf-8")
        if (any(part.count("_review_rows(") != 2 for part in (definitions, totals, cases))
                or "$decisions$" in definitions + totals + cases):
            raise ValueError("Unexpected dispute report input")
        if owner_decisions or owner_cases:
            bindings = binding_variants(("dispute-decisions.sql", "dispute_rights", "club_history_reader"))
            template = template.replace("-- include binding-variants.sql", bindings)
            def variants(functions):
                result = []
                for source, function in functions:
                    compact = "\n".join(line for line in source.splitlines() if line.strip())
                    for copied in (False, True):
                        hashes = []
                        for form in (source, compact):
                            body = report_definition(form, function, paged=True).split("$$")[1]
                            hashes.append(fingerprint(body.replace("_review_rows(", "_issue_rows(") if copied else body))
                        result.append(f"({str(copied).lower()},'{function}','{hashes[0]}','{hashes[1]}')")
                        # The summary and page call the same evidence function as
                        # the card. Either order of the independent updates works.
                        if function == "dispute_evidence":
                            old = PRIOR_DISPUTE_EVIDENCE
                            result.append(f"({str(copied).lower()},'{function}','{old}','{old}')")
                return ",\n".join(result)

            receipts = (SQL / "owner-cash.sql").read_text(encoding="utf-8")
            template = template.replace("-- include decision-variants.sql", variants((
                (definitions, "dispute_snapshot"), (definitions, "dispute_evidence"), (receipts, "owner_cash_review"))))
            template = template.replace("-- include summary-variants.sql", variants((
                (totals, "last_dispute"), (totals, "owner_decision_review"))))
            template = template.replace("@page_only@", str(owner_cases).lower())
            return template.replace("-- include owner-decisions.sql", cases if owner_cases else totals + "\n" + cases)
        bindings = binding_variants(("staff-history.sql", "history_options", "club_history_reader"))
        template = template.replace("-- include binding-variants.sql", bindings)
        return template.replace("-- include dispute-decisions.sql", "\n".join((definitions, totals, cases)))
    if owner:
        projection = (SQL / "owner-cash.sql").read_text(encoding="utf-8")
        if projection.count("_review_rows(") != 2 or "$cash$" in projection:
            raise ValueError("Unexpected owner receipt input")
        page_body = report_definition(review, "finance_cash_page", paged=True).split("$$")[1]
        template = template.replace("@original_page@", fingerprint(page_body))
        template = template.replace("@copied_page@", fingerprint(page_body.replace("_review_rows(", "_issue_rows(")))
        if template.count("@refresh_owner@") != 1 or template.count("-- include owner-cash.sql") != 1:
            raise ValueError("Missing owner receipt checks")
        template = template.replace("@refresh_owner@", "true" if refresh else "false")
        if refresh:
            # Preserve the signature, object identity, owner and existing grants on the stopped copy.
            statement, delimiter, _ = projection.partition("ALTER FUNCTION club.owner_cash_review(")
            if not delimiter or statement.count("CREATE FUNCTION club.owner_cash_review(") != 1:
                raise ValueError("Unexpected owner receipt definition")
            projection = statement.replace("CREATE FUNCTION club.owner_cash_review(",
                                           "CREATE OR REPLACE FUNCTION club.owner_cash_review(")
        return template.replace("-- include owner-cash.sql", projection)
    return template.replace("-- include cash-review.sql", review)


def issue_upgrade():
    """Add a separate pair of private, seekable projections without replacing earlier ones."""
    sql = checked_report_template("upgrade-issue-page.sql", check_versions=False)
    page = (SQL / "issue-page.sql").read_text(encoding="utf-8")
    helpers, variants = [], []
    for filename, stem, keys in (("reports.sql", "booking", 1), ("play.sql", "seat", 2)):
        old, new = f"{stem}_review_rows", f"{stem}_issue_rows"
        current = report_definition((SQL / filename).read_text(encoding="utf-8"), old, paged=True)
        if page.count(f"club.{old}(") != 1 or "entry_key uuid" not in current or "whole_period boolean" not in current:
            raise ValueError("Unexpected issue history input")
        helpers.extend(private_report(new, current, ",bigint" * keys + ",boolean"))
        page = page.replace(f"club.{old}(", f"club.{new}(")

        # Early four-argument journals, then seekable and complete reports.
        # Either version of the seat projection may already be installed.
        for arity, definition in ((4, prior_review(old, current)), (4 + keys, prior_page(current)), (5 + keys, current)):
            types = "integer, integer, timestamp with time zone, timestamp with time zone"
            defaults = []
            if arity > 4:
                types += ", bigint" * keys
                defaults.extend(["0"] * keys)
            if arity == 5 + keys:
                types += ", boolean"
                defaults.append("false")
            args = "'" + ", ".join(defaults) + "'" if defaults else "NULL"
            bodies = [definition]
            if stem == "seat":
                bodies.append(seat_game_facts(definition, previous=arity == 7))
            for body in bodies:
                fingerprint = sha256(body.split("$$")[1].encode("utf-8")).hexdigest()
                variants.append(f"('{stem}',{arity},'{types}',{args},'{fingerprint}')")
    sql = sql.replace("-- include journal-variants.sql", ",\n".join(variants))
    sql = sql.replace("-- include issue-rows.sql", "\n".join(helpers))
    return sql.replace("-- include issue-page.sql", page)


def journal_upgrade():
    # Keep every existing function, including SELECT * callers on pre-key
    # copies. Give the journal its own two private, keyed inputs taken from
    # the fresh schema. No user-supplied SQL or table grants.
    journal = (SQL / "issue-journal.sql").read_text(encoding="utf-8")
    helpers = []
    for filename, stem in (("reports.sql", "booking"), ("play.sql", "seat")):
        old, new = f"{stem}_review_rows", f"{stem}_journal_rows"
        definition = report_definition((SQL / filename).read_text(encoding="utf-8"), old)
        if journal.count(f"club.{old}(") != 1 or "entry_key uuid" not in definition:
            raise ValueError("Unexpected journal input")
        helpers.extend(private_report(new, definition))
        journal = journal.replace(f"club.{old}(", f"club.{new}(")
    sql = checked_report_template("upgrade-issue-journal.sql")
    sql = sql.replace("-- include journal-rows.sql", "\n".join(helpers))
    return sql.replace("-- include issue-journal.sql", journal)


def migrate(db, identity, clean, *, channels, accounts=False, login_settings=False, device_format=None,
            reissue_format=None, recovery=False, staff_format=None, pay_format=None, statement_format=None, history_format=None,
            finance_format=None, summary_format=None, legacy_format=None, journal_format=None, page_format=None,
            complete_format=None, seat_format=None, issue_format=None, cash_format=None, review_format=None,
            owner_cash_format=None, owner_orders_format=None, dispute_format=None, notice_format=None, refund_format=None,
            refund_report_format=None, owner_decisions_format=None, notice_filter_format=None, owner_cases_format=None,
            inbox_match_format=None, dispute_moves_format=None, customer_history_format=None):
    start, target = route(accounts, channels, login_settings, device_format, reissue_format, recovery,
                          staff_format, pay_format, statement_format, history_format, finance_format, summary_format,
                          legacy_format, journal_format, page_format, complete_format, seat_format, issue_format, cash_format, review_format,
                          owner_cash_format, owner_orders_format, dispute_format, notice_format, refund_format,
                          refund_report_format, owner_decisions_format, notice_filter_format, owner_cases_format,
                          inbox_match_format, dispute_moves_format, customer_history_format)

    def resource(name):
        return (SQL / name).read_text(encoding="utf-8")

    sql = resource("upgrade.sql").replace("@installation@", str(UUID(identity)))
    sql = sql.replace("-- include accounts.sql", resource("upgrade-2.sql") if accounts else "")
    if accounts:
        for name in ("identity.sql", "staff-roles.sql"):
            sql = sql.replace("-- include " + name, resource(name))
    if customer_history_format:
        sql = sql.replace("-- include channels.sql", customer_history_upgrade())
    elif dispute_moves_format:
        sql = sql.replace("-- include channels.sql", dispute_moves_upgrade())
    elif inbox_match_format:
        template = resource("upgrade-inbox-match.sql")
        if template.count("-- include simulator.sql") != 1 or template.count("-- include inbox-match.sql") != 1:
            raise ValueError("Missing inbox checks")
        channels_sql = resource("channels.sql")
        simulator = "\n".join(f"CREATE OR REPLACE FUNCTION club.{name}(" +
                              report_definition(channels_sql, name, paged=True)
                              for name in ("simulate_channels", "resolve_channel"))
        match = template.replace("-- include simulator.sql", simulator)
        sql = sql.replace("-- include channels.sql", match.replace("-- include inbox-match.sql", resource("inbox-match.sql")))
    elif owner_cases_format:
        sql = sql.replace("-- include channels.sql", cash_upgrade(existing=True, owner_cases=True))
    elif owner_decisions_format:
        sql = sql.replace("-- include channels.sql", cash_upgrade(existing=True, owner_decisions=True))
    elif refund_report_format:
        sql = sql.replace("-- include channels.sql", cash_upgrade(existing=True, refund_report=True))
    elif refund_format:
        sql = sql.replace("-- include channels.sql", refund_upgrade())
    elif notice_filter_format:
        sql = sql.replace("-- include channels.sql", notice_upgrade(filters_only=True))
    elif notice_format:
        sql = sql.replace("-- include channels.sql", notice_upgrade())
    elif dispute_format:
        sql = sql.replace("-- include channels.sql", cash_upgrade(existing=True, disputes=True))
    elif owner_cash_format or owner_orders_format:
        sql = sql.replace("-- include channels.sql",
                          cash_upgrade(existing=True, owner=True, refresh=owner_orders_format is not None))
    elif review_format:
        sql = sql.replace("-- include channels.sql", cash_upgrade(existing=True))
    elif cash_format:
        sql = sql.replace("-- include channels.sql", cash_upgrade())
    elif issue_format:
        sql = sql.replace("-- include channels.sql", issue_upgrade())
    elif seat_format:
        sql = sql.replace("-- include channels.sql", seat_upgrade())
    elif complete_format:
        sql = sql.replace("-- include channels.sql", page_upgrade(complete=True))
    elif page_format:
        sql = sql.replace("-- include channels.sql", page_upgrade())
    elif journal_format:
        sql = sql.replace("-- include channels.sql", journal_upgrade())
    elif legacy_format:
        # Validate and normalize the booking/refund pair before installing
        # the summary. Failure in either stage rolls back both on the copy.
        reports = finance_upgrade(legacy=True) + "\n" + owner_summary_upgrade(legacy=True)
        sql = sql.replace("-- include channels.sql", reports)
    elif summary_format:
        sql = sql.replace("-- include channels.sql", owner_summary_upgrade())
    elif finance_format:
        sql = sql.replace("-- include channels.sql", finance_upgrade())
    elif history_format:
        sql = sql.replace("-- include channels.sql", resource("upgrade-staff-history.sql"))
        sql = sql.replace("-- include staff-history.sql", resource("staff-history.sql"))
    elif statement_format:
        sql = sql.replace("-- include channels.sql", statement_upgrade())
    elif pay_format:
        sql = sql.replace("-- include channels.sql", resource("upgrade-coach-pay.sql"))
        sql = sql.replace("-- include coach-pay.sql", resource("coach-pay.sql"))
    elif staff_format:
        bundle = resource("upgrade-staff.sql")
        for name in ("staff-devices.sql", "staff-reissue.sql", "channel-login.sql", "channel-recovery.sql"):
            body = "NULL;" if target == 3 and name.startswith("channel-") else resource(name)
            bundle = bundle.replace("-- include " + name, body)
        sql = sql.replace("-- include channels.sql", bundle)
    elif recovery:
        sql = sql.replace("-- include channels.sql", resource("channel-recovery.sql"))
    elif reissue_format:
        sql = sql.replace("-- include channels.sql", resource("staff-reissue.sql"))
    elif device_format:
        sql = sql.replace("-- include channels.sql", resource("staff-devices.sql"))
    elif login_settings:
        sql = sql.replace("-- include channels.sql", resource("channel-login.sql"))
    else:
        sql = sql.replace("-- include channels.sql", resource("upgrade-5.sql") if target == 5 else "")
    if target == 5 and start != target:
        sql = sql.replace("-- include source.sql", resource("upgrade-3.sql" if channels else "upgrade-4.sql"))
        for name in ("link-reader.sql", "channel-removal.sql", "channel-login.sql"):
            sql = sql.replace("-- include " + name, resource(name))
    sql = sql.replace("@from@", str(start)).replace("@to@", str(target))
    passwords = {}
    if channels:
        # Only the two new roles get generated credentials. Use the same grants
        # and fixtures as a fresh installation. None of the staff codes change.
        passwords = {name: secrets.token_hex(32) for name in CHANNEL_PASSWORDS}
        sql = sql.replace("@consent@", passwords["CLUB_CONSENT_PASSWORD"])
        sql = sql.replace("@writer@", passwords["CLUB_WRITER_PASSWORD"])
        for path in (SQL / "consent.sql", ROOT / "infra/stand/channel-links.sql", SQL / "link-status.sql"):
            sql = sql.replace("-- include " + path.name, path.read_text(encoding="utf-8"))
    if "-- include " in sql:
        raise ValueError("Missing upgrade resource")
    # In single-user -j mode a semicolon followed by a blank line ends input.
    # Submit one block: an error must prevent the post-COMMIT result row.
    block = "\n".join(line for line in sql.splitlines() if line.strip()) + "\n\n"
    result = subprocess.run(
        ["postgres", "--single", "-D", db, "-j", "-c", "log_statement=none",
         "-c", "log_min_error_statement=panic", "postgres"],
        input=block.encode("utf-8"), cwd=db.parent, env=clean, capture_output=True, timeout=30, check=True)
    if result.stdout.count(b'migo_upgrade_complete = "ok"') != 1:
        if customer_history_format and any(message in (result.stderr or b"") for message in
                                           (b"Expected earlier customer directory", b"Inconsistent customer history",
                                            b"Unexpected customer history privileges")):
            raise CustomerHistoryRefused("Expected the earlier D2 directory and intact customer history. No copy created.")
        if dispute_moves_format and any(message in (result.stderr or b"") for message in
                                        (b"Expected pre-journal LocalClub reports", b"Expected earlier dispute evidence")):
            raise DisputeMovesRefused("Expected the earlier D2 dispute evidence and report grants. No copy created.")
        if inbox_match_format and b"Expected earlier inbox delivery" in (result.stderr or b""):
            raise InboxMatchCopyRefused("Expected the earlier LocalClub inbox and simulator. No copy created.")
        if (owner_decisions_format or owner_cases_format) and any(message in (result.stderr or b"") for message in
                                          (b"Expected pre-journal LocalClub reports", b"Expected pre-cash LocalClub",
                                           b"Expected earlier cash module", b"Expected prior owner decision source")):
            if owner_cases_format:
                raise OwnerDecisionsCopyRefused("Expected an owner decision summary without a case list. No copy created.")
            raise OwnerDecisionsCopyRefused("Expected D2 decisions and owner receipts without counts. No copy created.")
        if refund_report_format and any(message in (result.stderr or b"") for message in
                                        (b"Expected pre-journal LocalClub reports", b"Expected pre-cash LocalClub",
                                         b"Expected earlier cash module", b"Expected earlier refund report source")):
            raise RefundReportCopyRefused("Expected D2 receipts and checked refunds without details. No copy created.")
        if refund_format and b"Expected earlier refund ledger" in (result.stderr or b""):
            raise RefundCopyRefused("Expected the earlier refund ledger and its original access. No copy created.")
        if notice_filter_format and b"Expected earlier D2 review" in (result.stderr or b""):
            raise NoticeFilterCopyRefused("Expected D2 inbox recovery without filters. No copy created.")
        if notice_format and b"Expected earlier D2 inbox" in (result.stderr or b""):
            raise NoticeCopyRefused("Expected the original D2 inbox without manual review. No copy created.")
        if dispute_format and any(message in (result.stderr or b"") for message in
                                  (b"Expected pre-journal LocalClub reports", b"Expected pre-cash LocalClub",
                                   b"Expected earlier cash module", b"Expected earlier D2 dispute source")):
            raise DisputeCopyRefused("Expected D2 history and receipt ledger without decisions. No copy created.")
        if (cash_format or review_format or owner_cash_format or owner_orders_format) and b"Cash rows changed" in (result.stderr or b""):
            raise CashRowsChanged("The new receipt totals disagree with the original orders. No copy created.")
        if (review_format or owner_cash_format or owner_orders_format) and any(message in (result.stderr or b"") for message in
                                  (b"Expected pre-journal LocalClub reports", b"Expected pre-cash LocalClub",
                                   b"Expected earlier cash module")):
            if owner_orders_format:
                raise CashCopyRefused("Expected the earlier owner receipt summary. No copy created.")
            if owner_cash_format:
                raise CashCopyRefused("Expected receipt pages without owner cash totals. No copy created.")
            raise CashCopyRefused("Expected a recognized cash ledger without a receipt summary. No copy created.")
        if cash_format and any(message in (result.stderr or b"") for message in
                               (b"Expected pre-journal LocalClub reports", b"Expected pre-cash LocalClub")):
            raise CashCopyRefused("Expected an earlier journal with paging and no cash records. No copy created.")
        if issue_format and b"Issue history changed" in (result.stderr or b""):
            raise IssueHistoryChanged("The payment journal no longer matches the original evidence. No copy created.")
        if issue_format and any(message in (result.stderr or b"") for message in
                                (b"Expected pre-journal LocalClub reports", b"Expected earlier issue journal")):
            raise IssuePageRefused("Expected an earlier journal with the original access rules. No copy created.")
        if seat_format and b"Seat rows changed" in (result.stderr or b""):
            raise SeatRowsChanged("The updated seat report differs from the original. No copy created.")
        if seat_format and any(message in (result.stderr or b"") for message in
                               (b"Expected pre-journal LocalClub reports", b"Expected earlier seat reports")):
            raise SeatCopyRefused("Expected complete reports with an earlier seat projection. No copy created.")
        if complete_format and any(message in (result.stderr or b"") for message in
                                   (b"Expected pre-journal LocalClub reports", b"Expected unpaged LocalClub journal",
                                    b"Expected paged LocalClub journal")):
            raise PageCopyRefused("Expected compatible finance pages without complete totals. No copy created.")
        if page_format and any(message in (result.stderr or b"") for message in
                               (b"Expected pre-journal LocalClub reports", b"Expected unpaged LocalClub journal")):
            raise PageCopyRefused("Expected compatible reports with a journal and no paging. No copy created.")
        if journal_format and b"Expected pre-journal LocalClub reports" in (result.stderr or b""):
            raise JournalCopyRefused("Expected compatible owner reports without a journal. No copy created.")
        if legacy_format and any(message in (result.stderr or b"") for message in
                                 (b"Expected earlier finance pair", b"Expected classified LocalClub reports")):
            raise OwnerSummaryRefused("Expected compatible legacy LocalClub reports. No copy created.")
        if summary_format and b"Expected classified LocalClub reports" in (result.stderr or b""):
            raise OwnerSummaryRefused("Expected the earlier classified LocalClub reports. No copy created.")
        if finance_format and b"Expected earlier finance pair" in (result.stderr or b""):
            raise FinanceCopyRefused("Expected an earlier finance pair. No copy created.")
        if statement_format and b"Expected earlier coach projection" in (result.stderr or b""):
            raise CoachCopyRefused("Expected the earlier coach projection. No copy created.")
        if pay_format and b"Missing or inconsistent historical coach quote" in (result.stderr or b""):
            raise CoachCopyRefused("Missing or inconsistent historical coach quote. No copy created.")
        if pay_format and b"Expected pre-accrual LocalClub" in (result.stderr or b""):
            raise CoachCopyRefused("Expected a club with tariff history and without coach pay. No copy created.")
        if staff_format and b"Staff modules already installed" in (result.stderr or b""):
            raise StaffAlreadyCurrent("All staff modules for this format are already installed")
        raise ValueError("PostgreSQL did not confirm the upgrade")
    return passwords


def upgrade(source, destination, *, channels=False, accounts=False, login_settings=False, device_format=None,
            reissue_format=None, recovery=False, staff_format=None, pay_format=None, statement_format=None, history_format=None,
            finance_format=None, summary_format=None, legacy_format=None, journal_format=None, page_format=None,
            complete_format=None, seat_format=None, issue_format=None, cash_format=None, review_format=None,
            owner_cash_format=None, owner_orders_format=None, dispute_format=None, notice_format=None, refund_format=None,
            refund_report_format=None, owner_decisions_format=None, notice_filter_format=None, owner_cases_format=None,
            inbox_match_format=None, dispute_moves_format=None, customer_history_format=None):
    check_paths(source, destination)
    for name in ("state.json", "launcher.lock", "staff-links.key"):
        if os.path.lexists(source / name):
            plain(source / name)
    with installation(source, None, ROOT) as state:
        start, target = route(accounts, channels, login_settings, device_format, reissue_format, recovery,
                              staff_format, pay_format, statement_format, history_format, finance_format, summary_format,
                              legacy_format, journal_format, page_format, complete_format, seat_format, issue_format, cash_format, review_format,
                              owner_cash_format, owner_orders_format, dispute_format, notice_format, refund_format,
                              refund_report_format, owner_decisions_format, notice_filter_format, owner_cases_format,
                              inbox_match_format, dispute_moves_format, customer_history_format)
        if (state["format"] != f"local-club/{start}" or (FORMAT, CHANNEL_FORMAT) != ("local-club/3", "local-club/5")
                or any(not isinstance(value, str) for name, value in state.items() if name.startswith("CLUB_"))):
            raise ValueError("Choose the upgrade flags for this installation format")
        check_cluster(source / "data")
        clean = clean_environment()
        if not subprocess.check_output(["postgres", "--version"], env=clean).startswith(b"postgres (PostgreSQL) 18."):
            raise ValueError("PostgreSQL 18 required")
        stage = Path(tempfile.mkdtemp(dir=destination.parent, prefix=".migo-copy-"))
        db = stage / "data"
        try:
            shutil.copytree(source / "data", db, symlinks=True)
            check_cluster(db)
            check_settings(db)
            extra = migrate(db, state["CLUB_INSTALLATION"], clean, channels=channels, accounts=accounts,
                            login_settings=login_settings, device_format=device_format, reissue_format=reissue_format,
                            recovery=recovery, staff_format=staff_format, pay_format=pay_format,
                            statement_format=statement_format, history_format=history_format,
                            finance_format=finance_format, summary_format=summary_format, legacy_format=legacy_format,
                            journal_format=journal_format, page_format=page_format, complete_format=complete_format,
                            seat_format=seat_format, issue_format=issue_format, cash_format=cash_format,
                            review_format=review_format, owner_cash_format=owner_cash_format,
                            owner_orders_format=owner_orders_format, dispute_format=dispute_format,
                            notice_format=notice_format, refund_format=refund_format,
                            refund_report_format=refund_report_format, owner_decisions_format=owner_decisions_format,
                            notice_filter_format=notice_filter_format, owner_cases_format=owner_cases_format,
                            inbox_match_format=inbox_match_format, dispute_moves_format=dispute_moves_format,
                            customer_history_format=customer_history_format)
            updated = dict(state, format=f"local-club/{target}", **extra)
            if "staff_links" in state:
                groups = state["staff_links"]["groups"]
                private_file(stage / "staff-links.key", (source / "staff-links.key").read_text(encoding="ascii"))
                if not hmac.compare_digest(link_tag(stage, state, groups), state["staff_links"]["tag"]):
                    raise ValueError("Staff links changed during copy")
                updated["staff_links"] = dict(groups=groups, tag=link_tag(stage, updated, groups))
            # Normal restricted restart, including prior device revocation. No HTTP.
            args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=True)
            run(args, clean, stage, state=updated, verify_upgrade=True)
            check_cluster(db)
            subprocess.run(["initdb", "--sync-only", "-D", db], env=clean, capture_output=True, check=True)
            (stage / "postgres.log").unlink(missing_ok=True)
            private_file(stage / "launcher.lock", "1")
            private_file(stage / "state.json", json.dumps(updated))
            if reopen(stage) != updated or reopen(source) != state:
                raise ValueError("Installation changed during copy")
            check_paths(source, destination)
            stage.rename(destination)
            return target
        except BaseException:
            # Never remove the files of a possibly still running server.
            if stage.exists() and not (db / "postmaster.pid").exists():
                shutil.rmtree(stage)
            raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--destination", type=Path, required=True)
    parser.add_argument("--upgrade-accounts", action="store_true",
                        help="Required for format 2 only. Upgrade each assignment to an independent identity.")
    parser.add_argument("--channel-links", action="store_true",
                        help="Create empty synthetic MAX and Telegram channels. Optional for format 2, required for 3.")
    parser.add_argument("--login-settings", action="store_true",
                        help="Add owner-managed sign-in to a stopped format 5 copy without changing existing links.")
    parser.add_argument("--staff-devices", type=int, choices=(3, 5),
                        help="Add staff session management to a stopped copy of this format. Use alone.")
    parser.add_argument("--staff-reissue", type=int, choices=(3, 5),
                        help="Add owner-assisted code reissue to a stopped copy of this format. Use alone.")
    parser.add_argument("--channel-recovery", action="store_true",
                        help="Add optional recovery to a stopped format 5 copy with owner reissue. Disabled by default.")
    parser.add_argument("--complete-staff", type=int, choices=(3, 5),
                        help="Install only missing staff modules on a copy. Keep the same format and policies.")
    parser.add_argument("--staff-history", type=int, choices=(3, 5),
                        help="Enable staff history on a stopped copy with D2 and existing event logs. Use alone.")
    parser.add_argument("--coach-pay", type=int, choices=(3, 5),
                        help="Add empty coach rules and journal on a stopped copy with tariff history. Use alone.")
    parser.add_argument("--coach-statement", type=int, choices=(3, 5),
                        help="Refresh the earlier coach projection on a stopped copy. Keep the journal. Use alone.")
    parser.add_argument("--finance", type=int, choices=(3, 5),
                        help="Refresh booking reconciliation and simulated refunds on a stopped copy. Use alone.")
    parser.add_argument("--owner-summary", type=int, choices=(3, 5),
                        help="Enable grouped owner counts on a stopped copy with classified reports. Use alone.")
    parser.add_argument("--legacy-reports", type=int, choices=(3, 5),
                        help="Update legacy 7/8-column reports, simulated refunds and owner counts on a stopped copy. Use alone.")
    parser.add_argument("--issue-journal", type=int, choices=(3, 5),
                        help="Enable finance issue history on a stopped copy with owner counts. Use alone.")
    parser.add_argument("--finance-pages", type=int, choices=(3, 5),
                        help="Enable pages and complete owner totals on a stopped copy with the issue journal. Use alone.")
    parser.add_argument("--complete-summary", type=int, choices=(3, 5),
                        help="Enable complete owner totals on a stopped copy with earlier finance pages. Use alone.")
    parser.add_argument("--seat-reports", type=int, choices=(3, 5),
                        help="Read game terms once per game on a copy with complete owner reports. Use alone.")
    parser.add_argument("--issue-pages", type=int, choices=(3, 5),
                        help="Read earlier events on a stopped copy with an existing payment journal. Use alone.")
    parser.add_argument("--cash-receipts", type=int, choices=(3, 5),
                        help="Enable synthetic receipt reconciliation on a stopped copy with issue pages. Use alone.")
    parser.add_argument("--cash-review", type=int, choices=(3, 5),
                        help="Add a read-only summary on a stopped copy with existing synthetic receipts. Use alone.")
    parser.add_argument("--owner-orders", type=int, choices=(3, 5),
                        help="Refresh the initial owner receipt summary on a stopped copy. Use alone.")
    parser.add_argument("--owner-cash", type=int, choices=(3, 5),
                        help="Add owner counts on a stopped copy with receipt pages for finance. Use alone.")
    parser.add_argument("--dispute-decisions", type=int, choices=(3, 5),
                        help="Add owner-only dispute decisions on a stopped D2 copy with receipts and staff history. Use alone.")
    parser.add_argument("--customer-history", type=int, choices=(3, 5),
                        help="Enable earlier customer visits and card events on a stopped D2 copy. Use alone.")
    parser.add_argument("--dispute-moves", type=int, choices=(3, 5),
                        help="Include booking transfers in existing D2 dispute reviews on a stopped copy. Use alone.")
    parser.add_argument("--notice-review", type=int, choices=(3, 5),
                        help="Add owner-only inbox recovery on a stopped D2 copy. Use alone.")
    parser.add_argument("--inbox-match", type=int, choices=(3, 5),
                        help="Verify inbox messages and prevent duplicate channel attempts on a stopped copy. Use alone.")
    parser.add_argument("--notice-filters", type=int, choices=(3, 5),
                        help="Add inbox filters on a stopped D2 copy with manual recovery. Use alone.")
    parser.add_argument("--refund-balance", type=int, choices=(3, 5),
                        help="Check refund parts and balances before new reservations on a stopped copy. Use alone.")
    parser.add_argument("--owner-decisions", type=int, choices=(3, 5),
                        help="Add current decision totals to a stopped D2 copy with a decision journal. Use alone.")
    parser.add_argument("--owner-cases", type=int, choices=(3, 5),
                        help="Add a separate owner list on a stopped D2 copy with decision totals. Use alone.")
    parser.add_argument("--refund-report", type=int, choices=(3, 5),
                        help="Add finance detail to a stopped D2 copy with receipts and checked refunds. Use alone.")
    options = parser.parse_args()
    flags = dict(channels=options.channel_links, accounts=options.upgrade_accounts,
                 login_settings=options.login_settings, device_format=options.staff_devices,
                 reissue_format=options.staff_reissue, recovery=options.channel_recovery,
                 staff_format=options.complete_staff, pay_format=options.coach_pay,
                 statement_format=options.coach_statement, history_format=options.staff_history,
                 finance_format=options.finance, summary_format=options.owner_summary, legacy_format=options.legacy_reports,
                 journal_format=options.issue_journal, page_format=options.finance_pages,
                 complete_format=options.complete_summary, seat_format=options.seat_reports, issue_format=options.issue_pages,
                 cash_format=options.cash_receipts, review_format=options.cash_review,
                 owner_cash_format=options.owner_cash, owner_orders_format=options.owner_orders,
                 dispute_format=options.dispute_decisions, notice_format=options.notice_review,
                 refund_format=options.refund_balance, refund_report_format=options.refund_report,
                 owner_decisions_format=options.owner_decisions, notice_filter_format=options.notice_filters,
                 owner_cases_format=options.owner_cases, inbox_match_format=options.inbox_match,
                 dispute_moves_format=options.dispute_moves, customer_history_format=options.customer_history)
    try:
        version, _ = route(**flags)
    except ValueError as error:
        parser.error(str(error))
    try:
        result = upgrade(options.source, options.destination, **flags)
    except (CoachCopyRefused, FinanceCopyRefused, OwnerSummaryRefused, JournalCopyRefused, PageCopyRefused,
            SeatCopyRefused, SeatRowsChanged, IssuePageRefused, IssueHistoryChanged,
            CashCopyRefused, CashRowsChanged, DisputeCopyRefused, DisputeMovesRefused, CustomerHistoryRefused,
            NoticeCopyRefused, RefundCopyRefused,
            RefundReportCopyRefused, OwnerDecisionsCopyRefused, NoticeFilterCopyRefused, InboxMatchCopyRefused) as error:
        raise SystemExit(str(error)) from None
    except StaffAlreadyCurrent:
        raise SystemExit("Staff modules are up to date for this format. No copy created.") from None
    except (OSError, ValueError, subprocess.SubprocessError, KeyboardInterrupt):
        raise SystemExit(f"Copy not published. Check stopped LocalClub {version}, PG18, Release build and private folders.") from None
    print(f"LocalClub {result} copy verified. Use the original separate codes file. Keep the stopped source for rollback.")
