"""D5: versioned effective windows и D4 запись на той же PostgreSQL D3 книге, без внешнего транспорта."""
import argparse
import asyncio
import base64
from copy import deepcopy
from dataclasses import dataclass
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import secrets
import signal
import subprocess
import tempfile

import confirm_effects
from lesson_restore import LessonBackup, run_joint
import probe_booking_confirm as confirmation
from check_catalog import A, A1, MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures, owner_sql
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_confirm import MANIFEST as D4_CONTRACT, WRITER, check_manifest, migrate as verify_confirm_profile, setup_d4_writer, verify_migrations
from probe_booking_hold import migrate as apply_hold
from probe_booking_holder import migrate as apply_holder
from probe_booking_promotion import migrate as apply_promotion
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata, setup as setup_d2
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

VERSION = "20261217000300_AvailabilityPolicyBaseline"
HISTORY = 'migo_meta."__AvailabilityPolicyMigrationsHistory"'
ACL = ROOT / "infra/stand/d5-availability-bridge.sql"
MANIFEST = ROOT / "infra/stand/d5-permissions-v1.json"
GUARD = "migo_d5_reader_guard"
LOGIN = ("migo_probe_resolver",WRITER)
PLACEMENT = "migo_d5_bridge.matches_placement(uuid,uuid,uuid,uuid,uuid)"
PLACEMENT_SQL = ROOT / "infra/stand/d5-typed-placement.sql"
PRICE = "migo_d5_availability.service_price"
PRICE_COLUMNS = "tenant_id venue_id principal_id booking_id snapshot_id checksum payload"
PRICE_SQL = ROOT / "infra/stand/d5-service-price.sql"
STORED_PRICE = "D5 stored price: lost response recovered with exact receipt and document, wrong offset, offer, edition, club and session revoked during tenant wait denied."
CHOICE_RESULT = "D5 choice recovery: original selection matched without service configuration, no duplicate, wrong offer, resources, key, club and revoked session denied."
TAB_RESULT = "D5 tab recovery: D2 partition survived a new session, sessionStorage retained 1100, late result ignored, exact receipt cleared only A, B and revoked denied."
TAB_PROBE = ROOT / "tests/schedule-read/choice-roundtrip.mjs"
WEB_HISTORY = "D5 web history: shared staff login, current view and logout, two devices, Next.js and D2 on source with writes blocked, exact time and ID agreed at 1100, 2/1/0 venues for A/B/revoked, wrong placement, site and stale view denied, live A reorder during final D2 denied the pending receipt, both devices recovered court 2 at 1100, B unchanged, initial list changed twice during final D2, 503 then retry on both A devices, separate order publisher, cold and resumed desks at A4 B1, B retained its own UTC receipt at 1800 by time and ID."
BOOKING_HISTORY = "D5 booking history: without a tab, exact court time and booking ID agree at 1100, 12 scoped plans with both common buffer edges and overflow limits, writes blocked, B denied A, ID lookup cancelled during wait, time lookup denied after D2 revocation, held HTTP receipt denied with 403, B device still current, same clean backend."
RESTORED_HISTORY = "D5 restored history: original booking found by court time before reading the known key, exact ID and price matched before and after the same court reorder, B at 1800 with one exact UTC window, distinct B v2 receipt without price, B/A/B exact, swapped quotes denied, 12 scoped plans with both common buffer edges and overflow limits, read only."
TAB_ID = r"\t([a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})"
TAB_TRANSFER = re.compile(r"D5 tab transfer: (\{[ -~]{1,638}\})\t(\{[ -~]{1,718}\})" + TAB_ID * 3)
RESTORED_CHOICE = "D5 restored choice: matched the original receipt without service configuration or supplied buffers, read only."
RESTORED_PRICE = "D5 restored price: original 1100, two exact rate windows, stable receipt and quote, wrong offset and mismatches denied, both clubs denied mismatched D2 route, account and session by price, selection, ID and time, read only."
CONFIRM_PRICE_RESULT = "D5 priced confirmation: tariff changed during wait, expiry rolled back pending rows, original replayed, equal-total replacement and missing selection denied."
HISTORY_RESULT = "D5 price history: original 1100 and two rates after reload, wrong receipt, club and revoked session denied, in-memory payload."
TARIFF_RESULT = "D5 tariff: two independent books accepted one publication, waiting confirmation and selection declined, equal total in A, B unchanged."
SHARED_TARIFF_RESULT = "D5 shared tariff: repriced after inserts, all effects rolled back, both books require a new selection, B unchanged."
TARIFF_HISTORY_RESULT = "D5 tariff history: restart from pause and live catch-up agree, old version IDs rejected, B unchanged, no ledger writes."
FUTURE_RATE_RESULT = "D5 future rate: A interval repriced to 1300, original booking and receipt still 1100, B selection still 1800. Staff revocation denied, one local audit row after replay."
BATCH_RATE_RESULT = "D5 batch rates: two windows in revision 3, 1400 across five slices, one additional audit row after replay, original 1100 and B 1800 unchanged."
STAFF_DRAFT_RESULT = (
    "D5 staff draft: A agreed 1100, current 1300, proposed 1400. B agreed 1800, proposed 1500. Equal morning plan denied, no preview writes."
    " Without tab: time and ID matched both full previews, wrong offset, buffer, foreign and unpriced denied."
    " Ordinary receipt unchanged across refusal, unpriced denied by time and ID."
    " Published history by time and ID: A 1100/1300/1400/paused, B 1950 less 150, no later rates."
    " Stale group: 450 to 650 blocked, disjoint rows reviewed at 2 and published once at 3."
    " Resolution: 1250 or 1400 by time and ID, kept current row, alternative and old choices denied."
    " History preview: 650 to 450, 1400 to 1200 by time and ID, booked 1100 unchanged, paused publication denied."
)
TARIFF_COMPARISON = "D5 tariff comparison: receipt A 1100 matched revision 1, later bases 1300 and 1400 then paused, writes blocked, B and revoked denied. A resumed at 1100 with new rates, B/A/B exact, swapped quotes denied."
REPLICA_RESULT = "D5 replica: notice after inserts rolled back A, no old or new offers until valid data, fresh choice required at 1100, B stayed 1800."
PUBLISHER_RESULT = "D5 publisher: revision changed after inserts without notice, A rolled back, two readers refreshed at 1100, B stayed 1800, original booking retained."
SELECTION_RESULT = "D5 selection: same time and price, new ID required for A, original B still valid."
PRICES_RESULT = "D5 priced starts: A 1100/1350/1350 then 1350, B five at 1800, verified local selection."
DRAFT_STARTS_RESULT = "D5 draft starts: A 1350/1350/0 then 0, B 1800/1800/1800/1700/1500 both times, foreign route denied, live prices unchanged."
LESSON_RESULT = "D5 web lessons: D2 and Next.js read A 45 and B 30/45/60/90, exact choice verified, second device isolated, stale view, club switch and changed amount denied, writes blocked."
LESSON_CONFIRMATION = "D5 lesson confirmation: Next.js West 30/45, verified 1950 - 150, one dispatch, discarded reply, exact receipt recovered by read, second device denied, fresh login read with original proof only, host restarted, protected journal unchanged and original receipt matched, stale snapshot rejected, writer stopped before and after acceptance, incomplete backup rejected, joint rollback rejected, independent backup restored into fresh directories."
DURATION_RESULT = "D5 durations: A 45 only before the break then none, B 30/45/60/90 at 1200/1800/2400/3600 both times, swapped choices denied, draft checked."
STARTS_RESULT = "D5 service starts: 3 then 1 in A, 5 then 5 in B, padded break and foreign route checked."
SLOT_RESULT = ("D5 service slots: Berlin 09:05-09:50 +01:00, UTC 08:05-08:50, "
               "input offset ignored, occupied, stale and revoked denied.")
PUBLICATION_RESULT = ("D5 service publication: early instance denied, stale confirmation rejected after tenant wait, "
                      "free and busy hidden, current price accepted, B unchanged.")
RELOAD_RESULT = ("D5 service reload: confirmation held its edition, same-process update accepted after commit, "
                 "stale read suppressed, current A and unchanged B eligible.")
OFFER_RESULT = ("D5 service offers: 45 play minutes, A 1100, B 1800, foreign claim denied, "
                "occupied A declined, B still eligible, no write.")
SERVICE_RESULT = ("D5 service times: A list, B stepped range, 45 min plus separate court and coach buffers, "
                  "new edition denied old key, original receipts recovered with writes blocked.")
PLACEMENT_RESULT = ("D5 placement: four invalid confirmations denied before occupancy and receipt, "
                    "scoped pair accepted, wrong permission, admission, venue, type and revoked session denied.")


def typed_contract(base):
    # The shared D6 test fixture stays on the original manifest, with no kind grant.
    contract = deepcopy(base)
    contract["readerGuard"]["select"]["migo_catalog.resource_venue"] += " kind"
    for role in ("readerGuard", "writerOverlay"):
        contract[role]["execute"].append(PLACEMENT)
    return contract


def install_placement(db):
    require(restored_read_enabled(), "D5 typed placement requires the disposable Stand workflow.")
    bootstrap(db, "D5 typed placement", "BEGIN; SET LOCAL ROLE migo_owner;\n" +
              PLACEMENT_SQL.read_text(encoding="utf-8") + f"""
              RESET ROLE; ALTER FUNCTION {PLACEMENT} OWNER TO {GUARD};
              GRANT EXECUTE ON FUNCTION {PLACEMENT} TO {WRITER}; COMMIT;
              """)


def install_prices(db, base):
    require(restored_read_enabled(), "D5 prices require the disposable Stand workflow.")
    contract = deepcopy(base)
    for privilege in ("select", "insert"):
        contract["writerOverlay"].setdefault(privilege, {})[PRICE] = PRICE_COLUMNS
    bootstrap(db, "D5 original price on the receipt", "BEGIN;\n" + PRICE_SQL.read_text(encoding="utf-8") + "\nCOMMIT;")
    return contract


def migrate(db,dotnet,*,reject=False):
    with db.migrator_lease() as password:
        got = subprocess.run([dotnet,MIGRATOR,"--effective-availability",db.socket],cwd=ROOT,env=db.env,
                              input=password+"\n",text=True,capture_output=True,timeout=18)
    db.assert_migrator_revoked()
    require(got.returncode != 0 and "SQLSTATE 23514" in got.stderr and
            "применение внутреннего источника доступности" in got.stderr if reject else
            got.returncode == 0 and "Внутренняя версия источника доступности подтверждена." in got.stdout,
            "Неожиданный результат opt-in D5 Up.")


def effective(db,contract,d4,*,drift=""):
    expected = set()
    for role,spec in ((WRITER,d4),(WRITER,contract["writerOverlay"]),(GUARD,contract["readerGuard"])):
        for p in ("usage","execute"):
            expected.update((role,p.upper(),name,"") for name in spec.get(p,[]))
        for p in ("select","insert"):
            expected.update((role,p.upper(),table,column) for table,columns in spec.get(p,{}).items()
                            for column in columns.split())
    actual = json.loads(bootstrap(db,"effective D5 writer/NOLOGIN definer",f"""
      BEGIN; {drift}
      {metadata(quoted_roles((WRITER,GUARD)))}
      ROLLBACK;
    """))
    ddl = contract["bridge"]
    typed = PLACEMENT in contract["writerOverlay"]["execute"]
    bridge = bootstrap(db,"scoped D5 functions",f"""
      SELECT count(*)={2 if typed else 1} AND bool_and(pg_get_userbyid(p.proowner)='{ddl["owner"]}' AND p.prosecdef
                 AND p.proconfig=ARRAY['search_path={ddl["searchPath"]}']
                 AND NOT EXISTS (SELECT FROM aclexplode(COALESCE(p.proacl,acldefault('f',p.proowner))) a WHERE a.grantee=0)
                 AND (p.proname<>'matches_placement' OR (
                     p.prorettype='boolean'::regtype AND NOT p.proretset AND NOT p.proisstrict
                     AND NOT EXISTS (SELECT FROM aclexplode(p.proacl) a
                         WHERE a.grantee NOT IN (p.proowner,'{WRITER}'::regrole::oid)))))
         FROM pg_proc p WHERE pronamespace='migo_d5_bridge'::regnamespace;
    """)
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]=={WRITER:True,GUARD:True}
            and actual["owners"] and not actual["memberships"] and bridge=="t"
            and bootstrap(db,"закрытые D5 namespaces для migo_api", """
                SELECT NOT has_schema_privilege('migo_api','migo_d5_availability','USAGE,CREATE')
                   AND NOT has_schema_privilege('migo_api','migo_d5_bridge','USAGE,CREATE');
                """)=="t")


def install_bridge(db,contract):
    bootstrap(db,"отдельный NOLOGIN bridge definer",
              f"CREATE ROLE {GUARD} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;",
              database="postgres")
    signature=contract["bridge"]["signature"]
    bootstrap(db,"закрыть D5 scoped occupancy bridge", "BEGIN; SET LOCAL ROLE migo_owner;\n"+
              ACL.read_text(encoding="utf-8")+f"""
              RESET ROLE; ALTER FUNCTION {signature} OWNER TO {GUARD};
              GRANT USAGE ON SCHEMA migo_d5_bridge TO {WRITER};
              GRANT EXECUTE ON FUNCTION {signature} TO {WRITER}; COMMIT;
              """)


RECEIPT_EVIDENCE = re.compile(r"D5 receipt evidence: v2/[0-9A-F]{64}")
TAB_EVIDENCE = re.compile(r"D5 tab evidence: [0-9A-F]{64}")
DIRECTORY_EVIDENCE = re.compile(r"D5 directory evidence: [0-9A-F]{64}")
ORDER_DIGEST = re.compile(r"D5 order backup: ([0-9A-F]{64})")
RESTORED_ORDERS = "D5 restored orders: separate archive reopened A4 B1 after publisher exit, both receipts by time and ID, previous key and revoked session denied."
DIRECTORY_TIMES = "D5 directory us list/id/time n=100 p50/p95/p99: "
TARIFF_TRANSFER = re.compile(r"D5 tariff transfer: ([A-Za-z0-9+/]{1,32768}={0,2})")
OFFLINE_TARIFFS = "D5 offline tariffs: A 1100/1300/1400 then paused, B 1800, old IDs denied, reader only."
LIVE_REPLICAS = "D5 live replicas: two independent readers withheld A before delivery, paused in reverse order, B stayed 1800."


async def exchange_replicas(readers, data):
    def frame(value):
        return base64.b64encode(json.dumps(value, separators=(",", ":")).encode())

    async def send(reader, payload, expected):
        reader.stdin.write(payload + b"\n")
        await reader.stdin.drain()
        line = await reader.stdout.readline()
        require(line in (expected + b"\n", expected + b"\r\n"), "Не подтверждён этап обновления тарифа D5.")

    initial = frame({name: data[name] for name in ("Active", "Neighbor")})
    for reader in readers:
        await send(reader, initial, b"active")
    for reader in readers:
        await send(reader, frame(data["Stopped"]["Manifest"]), b"withheld")
    # Neither process has received the next price document at the second barrier.
    for reader in reversed(readers):
        await send(reader, data["Stopped"]["Contents"].encode("ascii"), b"paused")
        reader.stdin.close()
        out, err = await reader.communicate()
        require(reader.returncode == 0 and not out and not err, "Ошибка завершения чтения тарифов D5.")


async def follow_tariffs(dotnet, transfer):
    data = json.loads(base64.b64decode(transfer, validate=True))
    readers = []
    try:
        for _ in range(2):
            readers.append(await asyncio.create_subprocess_exec(
                dotnet, SCHEDULE_READ_PROBE, "--follow-tariff-history", cwd=ROOT, env=clean_env(),
                stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE))
        await asyncio.wait_for(exchange_replicas(readers, data), timeout=10)
    finally:
        for reader in readers:
            if reader.returncode is None:
                try:
                    reader.kill()
                except ProcessLookupError:
                    pass
                await reader.communicate()


def check_tariff_transfer(dotnet, lines):
    candidates = [line for line in lines if line.startswith("D5 tariff transfer")]
    match = TARIFF_TRANSFER.fullmatch(candidates[0]) if len(candidates) == 1 else None
    require(match and len(match[1]) <= 32768, "D5 не передал один снимок тарифов.")
    reader = subprocess.run([dotnet, SCHEDULE_READ_PROBE, "--read-tariff-history"],
                            cwd=ROOT, env=clean_env(), input=match[1], text=True,
                            capture_output=True, timeout=10)
    require(reader.returncode == 0 and not reader.stderr and reader.stdout.splitlines() == [OFFLINE_TARIFFS],
            "Новый процесс не подтвердил историю тарифов D5.")
    asyncio.run(follow_tariffs(dotnet, match[1]))


def check_tab_transfer(lines):
    candidates = [line for line in lines if line.startswith("D5 tab transfer")]
    pair = TAB_TRANSFER.fullmatch(candidates[0]) if len(candidates) == 1 else None
    require(pair and pair[3] != pair[4] and pair[3] == pair[5],
            "D5 не передал одну пару для вкладки или перепутал назначения D2.")
    # Windows also requires SystemRoot to start Node.
    env = {key: os.environ[key] for key in ("PATH", "SystemRoot") if key in os.environ}
    reader = subprocess.run(["node", "--experimental-webstorage", "--disable-warning=ExperimentalWarning", TAB_PROBE],
                            cwd=ROOT, env=env,
                            input="\n".join(pair.groups()), text=True, capture_output=True, timeout=10)
    require(reader.returncode == 0 and not reader.stderr and reader.stdout == pair[1],
            "Вкладка не воспроизвела точный выбор D5 после перезапуска.")
    # Bind the original storage partition to the entire reply accepted by Web Storage.
    # Never supply this reference, the tab contents or the partition to the restored process.
    tab = f"D5/tab/v1\n{pair[3]}\n{pair[2]}".encode("utf-8")
    return "D5 tab evidence: " + sha256(tab).hexdigest().upper()


@dataclass(frozen=True)
class OrderBackup:
    vault: Path
    digest: str

    def verify(self):
        require(isinstance(self.vault, Path) and self.vault.parent == Path(tempfile.gettempdir())
                and re.fullmatch(r"migo-d5-orders-[a-zA-Z0-9_]{1,48}", self.vault.name)
                and isinstance(self.digest, str) and re.fullmatch(r"[0-9A-F]{64}", self.digest),
                "D5: invalid order backup reference.")
        file = self.vault / "orders.json"
        require(not self.vault.is_symlink() and not file.is_symlink() and file.is_file()
                and 0 < file.stat().st_size <= 2 * 1024 * 1024 and list(self.vault.iterdir()) == [file]
                and sha256(file.read_bytes()).hexdigest().upper() == self.digest,
                "D5: missing, unexpected or changed order backup.")


def check_order_tool(dotnet, orders):
    """Only trusted, synthetic files. All D5 source logins are already closed."""
    orders.verify()
    catalog = ROOT / "infra" / "stand" / "d5-history-directory.json"
    original = orders.vault / "orders.json"
    env = {k: v for k, v in clean_env().items()
           if k.upper() in {"PATH", "SYSTEMROOT", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT", "HOME"}}
    with tempfile.TemporaryDirectory(prefix="migo-d5-offline-") as directory:
        parent = Path(directory)
        target, second = parent / "restored", parent / "roundtrip.json"

        def invoke(action, *args, expected, code=0, destination=target):
            try:
                result = subprocess.run([dotnet, SCHEDULE_READ_PROBE, "--history-orders", action, catalog, destination, *args],
                                        cwd=ROOT, env=env, stdin=subprocess.DEVNULL, capture_output=True,
                                        text=True, timeout=10)
            except (OSError, subprocess.SubprocessError) as error:
                # TimeoutExpired includes the command line, including paths and the accepted digest.
                raise RuntimeError(f"D5: offline order tool {action} failed ({type(error).__name__}).") from None
            require(result.returncode == code and result.stdout == expected + "\n" and not result.stderr,
                    "D5: offline order tool failed.")

        denied = "D5 order operation failed."
        wrong = ("0" if orders.digest[0] != "0" else "1") + orders.digest[1:]
        invoke("restore", original, wrong, expected=denied, code=1)
        require(not list(parent.iterdir()), "D5: rejected restore left files.")
        invoke("restore", original, orders.digest, expected="D5 orders restored.")
        invoke("restore", original, orders.digest, expected=denied, code=1)
        invoke("verify", wrong, expected=denied, code=1)
        invoke("verify", orders.digest, expected="D5 orders match.")
        invoke("save", second, expected=orders.digest)
        invoke("save", second, expected=denied, code=1)
        require(second.is_file() and second.read_bytes() == original.read_bytes(), "D5: order archive changed.")
        vault, register, recovered = parent / "copies", parent / "register", parent / "recovered"
        vault.mkdir()
        register.mkdir()
        invoke("sync", vault, register, expected=denied, code=1)
        invoke("enroll", vault, register, expected="D5 order enroll OK.")
        invoke("enroll", vault, register, expected=denied, code=1)
        invoke("watch", vault, register, "1", "2", expected="D5 order sync OK.\nD5 order sync OK.")
        archive = vault / f"orders-{orders.digest}.json"
        marker = register / "accepted.sha256"
        require(list(vault.iterdir()) == [archive] and archive.read_bytes() == original.read_bytes()
                and marker.read_bytes() == orders.digest.encode("ascii"), "D5: incorrect accepted order archive.")
        invoke("recover", vault, register, destination=recovered, expected="D5 order recover OK.")
        invoke("current", vault, register, destination=recovered, expected="D5 order current OK.")
        invoke("verify", orders.digest, destination=recovered, expected="D5 orders match.")
        # A missing approved copy must stop the watcher and cold recovery.
        archive.rename(vault / "unaccepted.json")
        invoke("watch", vault, register, "1", "2", expected=denied, code=1)
        invoke("recover", vault, register, destination=parent / "unused", expected=denied, code=1)
        require(not (parent / "unused").exists() and not archive.exists()
                and marker.read_bytes() == orders.digest.encode("ascii"), "D5: accepted orders reset after copy loss.")
        orders.verify()
    require(not parent.exists(), "D5: leftover offline files.")
    print("D5 offline orders: new directory only, wrong digest and replacement denied, identical archive.", flush=True)
    print("D5 journal: two scans, one copy, independent recovery verified, missing copy stopped watch and recovery.", flush=True)


def concurrent_history(lines):
    # Rebuild the log from bounded numbers. A tag, a missing phase or a duplicate batch is a failure.
    order = ((1, 0), (1, 1), (2, 1), (2, 0), (3, 0), (3, 1))
    require(len(lines) == len(order), "D5 history requires six batches.")
    triple = "/".join([r"(0|[1-9][0-9]{0,7})"] * 3)
    labels = ("total", "connection", "tenant", "candidates", "route", "permission", "recorder")
    pattern = r"([1-3]) ([01]) 100 (0|[1-9][0-9]{0,6}) " + " ".join([triple] * len(labels))
    reports = []
    for expected, line in zip(order, lines, strict=True):
        match = re.fullmatch(pattern, line)
        require(match, "D5 history invalid batch.")
        batch, busy, completed, *values = map(int, match.groups())
        require((batch, busy) == expected and bool(completed) == bool(busy),
                "D5 history wrong order or no concurrent reads.")
        groups = [values[i:i+3] for i in range(0, len(values), 3)]
        require(groups[0][0] > 0 and all(p50 <= p95 <= p99 <= 35_000_000 for p50, p95, p99 in groups)
                and all(part[i] <= groups[0][i] for part in groups[1:] for i in range(3)),
                "D5 history invalid batch timings.")
        reports.append(f"D5 parallel history round={batch} A=100 B={completed} p50/p95/p99_us " +
                       " ".join(label + "=" + "/".join(map(str, group)) for label, group in
                                zip(labels, groups, strict=True)))
    return reports


def paced_history(lines):
    pairs = ((1, 0), (1, 1), (2, 1), (2, 0), (3, 0), (3, 1))
    order = [(pair, label) for index, pair in enumerate(pairs)
             for label in (("plain", "paced") if index % 2 else ("paced", "plain"))]
    require(len(lines) == len(order), "D5 history requires six pairs of paced batches.")
    count = r"(0|[1-9][0-9]{0,2})"
    triple = "/".join([r"(0|[1-9][0-9]{0,7})"] * 3)
    series = " ".join([count, triple, triple, triple])
    pattern = rf"([1-3]) ([01]) 100 (0|200) {count} {series} {series}"

    def report(name, size, period, values):
        late, *times = values
        parts = [times[i:i+3] for i in (0, 3, 6)]
        service, lag, total = parts
        require(late <= size and (service[0] > 0 if size else not any(times)) and
                all(x <= y <= z <= 35_000_000 for x, y, z in parts) and
                all(max(x, y) <= z for x, y, z in zip(*parts, strict=True)),
                "D5 history invalid paced timings.")
        for value, percentile in zip(lag, (50, 95, 99), strict=True):
            require((value >= period) == (late > size - size * percentile // 100),
                    "D5 history inconsistent late count.")
        labels = ("service", "lag", "total")
        return f"{name}_late={late} " + " ".join(f"{name}_{label}=" + "/".join(map(str, part))
                                                  for label, part in zip(labels, parts, strict=True))

    result = []
    for (expected, label), line in zip(order, lines, strict=True):
        match = re.fullmatch(label + " " + pattern, line)
        require(match, "D5 history invalid paced batch.")
        batch, busy, count_b, overlap, *values = map(int, match.groups())
        require((batch, busy) == expected and count_b == busy * 200 and overlap <= 100 and
                bool(overlap) == bool(busy), "D5 history wrong paced order, count or overlap.")
        result.append(f"D5 {label} history round={batch} A=100 B={count_b} overlap={overlap} p50/p95/p99_us " +
                      report("A", 100, 10_000, values[:10]) + " " + report("B", count_b, 5_000, values[10:]))
    return result


def history_guard(line, label):
    number = r"([1-9][0-9]{0,7})"
    triple = "/".join([number] * 3)
    pattern = r"(0|[1-9][0-9]{0,2}) (0|[1-9][0-9]{0,2}) " + " ".join([triple] * 6)
    match = re.fullmatch(re.escape(label) + " " + pattern, line)
    require(match, "D5 history invalid guard report.")
    generic, custom, *values = map(int, match.groups())
    groups = [values[i:i+3] for i in range(0, 18, 3)]
    require(generic + custom == 300 and all(p50 <= p95 <= p99 <= 35_000_000 for p50, p95, p99 in groups),
            "D5 history incomplete guard plans or invalid timings.")
    check = {"permission": "A=1200/600 revoked=denied",
             "recorder": "A=600/600 other=denied absent=denied authorized=unavailable foreign=hidden retry=matched",
             "candidate": "documents=matched boundaries=denied"}[label]
    return (f"D5 {label} pairs generic={generic} custom={custom} {check} "
            "B=3x100 plain prepared p50/p95/p99_us " +
            " ".join("/".join(map(str, group)) for group in groups))


def profile_history(db, dotnet, passwords):
    require(restored_read_enabled(), "D5 history requires the disposable Stand workflow.")
    got = subprocess.run([dotnet, SCHEDULE_READ_PROBE, "--profile-d5-history", db.socket],
                         cwd=ROOT, env=db.env, input="\n".join(passwords) + "\n",
                         text=True, capture_output=True, timeout=41)
    require(got.returncode != 19, "D5 history join rejected more than 4096 pairs for one active snapshot.")
    require(got.returncode in (0, 18) and not got.stderr, f"D5 history comparison failed at stage {got.returncode}.")
    lines = got.stdout.splitlines()
    header = " ".join([r"([0-9]{1,10})"] * 14)
    require(len(lines) == (1 if got.returncode else 25) and re.fullmatch(header, lines[0]),
            "D5 history invalid diagnostics.")
    stage, setup, elapsed, pairs, *counts = map(int, lines.pop(0).split())
    require((10 <= stage <= 17 or stage in (20, 21, 22, 23, 24, 25)) and setup <= elapsed <= 41_000 and pairs <= 300,
            "D5 history invalid stage or counts.")
    summary = (f"D5 history stage={stage} setup_ms={setup} elapsed_ms={elapsed} pairs={pairs} "
               "first plan_us/exec_us/shared/max_loops/max_join_removed before=" +
               "/".join(map(str, counts[:5])) + " after=" + "/".join(map(str, counts[5:])))
    require(got.returncode == 0, "Deadline exceeded. " + summary)
    require(stage == 17 and pairs == 300, "D5 history comparison incomplete.")
    require(counts[9] <= 4096, "D5 history join exceeded the fixture limit.")
    wait = re.fullmatch(r"wait ([1-9][0-9]{3,4})", lines[10])
    require(wait and 2000 <= int(wait[1]) <= min(35_000, elapsed), "D5 history invalid wait.")
    require(elapsed >= setup + int(wait[1]) + 12 * 990, "D5 history truncated cadence.")
    summary += f" tenant_wait_ms={wait[1]} B=unavailable A=recovered"
    # Do not forward arbitrary process output, even on failure. Two ordered rows of bounded aggregates.
    number = r"([1-9][0-9]{0,7})"
    group = "/".join([number] * 4)
    pattern = " ".join([number] * 3 + [group] * 3)
    reports = [summary, *concurrent_history(lines[2:8]), *paced_history(lines[11:23]),
               history_guard(lines[23], "candidate"), history_guard(lines[9], "recorder"),
               history_guard(lines[8], "permission")]
    for label, line in zip(("7e1b8fe", "current"), lines[:2], strict=True):
        match = re.fullmatch(pattern, line)
        require(match, "D5 history invalid profile.")
        values = tuple(map(int, match.groups()))
        first, estimate, blocks = values[:3]
        rounds = [values[i:i+4] for i in (3, 7, 11)]
        offset = 1 if label == "7e1b8fe" else 6
        require([first, blocks] == counts[offset:offset+2] and first <= 35_000_000 and estimate <= 65 and
                all(p50 <= p95 <= p99 <= 35_000_000 for p50, p95, p99, _ in rounds),
                "D5 history invalid percentiles or estimate.")
        reports.append(f"D5 history profile {label} (1024, 3x100): first_us={first} estimated={estimate} "
                       f"actual=1 shared={blocks} temp=0 p50/p95/p99_us/max_shared " +
                       " ".join("/".join(map(str, group)) for group in rounds))
    return reports


def run(db,dotnet,contract,d4,vault,lessons):
    roles = quoted_roles(LOGIN)
    passwords=[secrets.token_hex(24) for _ in LOGIN]
    try:
        bootstrap(db,"временные D5 fixture LOGIN", "BEGIN;"+"".join(
            f"ALTER ROLE {actor} LOGIN PASSWORD '{secret}'; GRANT CONNECT ON DATABASE migo_stand TO {actor};"
            for actor,secret in zip(LOGIN,passwords,strict=True))+"COMMIT;")
        got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--confirm-effective-availability",db.socket],
                           cwd=ROOT,env={**db.env, "MIGO_D5_ORDER_VAULT": vault.name,
                                         "MIGO_D5_LESSON_VAULT": lessons.name},
                           input="\n".join([*passwords,db.owner_password])+"\n",
                           text=True,capture_output=True,timeout=28)
        lines = got.stdout.splitlines()
        evidence = [line for line in lines if line.startswith("D5 receipt evidence")]
        catalog = [line for line in lines if line.startswith("D5 directory evidence")]
        facts = [line for line in lines if line.startswith("Availability D5: ")]
        parity = [line for line in lines if line.startswith("D5 parity C3B2A: ")]
        info=next((line for line in got.stderr.splitlines() if line.startswith("Availability D5 runtime:")
                   and len(line)<=230),"без безопасного сообщения")
        results = (PLACEMENT_RESULT, SERVICE_RESULT, OFFER_RESULT, RELOAD_RESULT, PUBLICATION_RESULT,
                   SLOT_RESULT, STARTS_RESULT, PRICES_RESULT, DRAFT_STARTS_RESULT, DURATION_RESULT, LESSON_RESULT,
                   LESSON_CONFIRMATION, SELECTION_RESULT, TARIFF_RESULT,
                   SHARED_TARIFF_RESULT, TARIFF_HISTORY_RESULT, FUTURE_RATE_RESULT, BATCH_RATE_RESULT,
                   STAFF_DRAFT_RESULT, REPLICA_RESULT, PUBLISHER_RESULT, TARIFF_COMPARISON, HISTORY_RESULT, CONFIRM_PRICE_RESULT,
                   STORED_PRICE, CHOICE_RESULT, BOOKING_HISTORY, WEB_HISTORY, DECISIONS)
        require(got.returncode==0 and len(facts)==5 and len(parity)==1
                and len(evidence) == 1 and RECEIPT_EVIDENCE.fullmatch(evidence[0])
                and len(catalog) == 1 and DIRECTORY_EVIDENCE.fullmatch(catalog[0])
                and all(lines.count(marker) == 1 for marker in results)
                and sum(line.startswith("D5 selection:") for line in lines) == 1
                and sum(line.startswith("D5 priced confirmation:") for line in lines) == 1
                and sum(line.startswith("D5 price history:") for line in lines) == 1
                and sum(line.startswith("D5 stored price:") for line in lines) == 1
                and sum(line.startswith("D5 choice recovery:") for line in lines) == 1
                and sum(line.startswith("D5 booking history:") for line in lines) == 1
                and sum(line.startswith("D5 web history:") for line in lines) == 1
                and sum(line.startswith("D5 tariff:") for line in lines) == 1
                and sum(line.startswith("D5 shared tariff:") for line in lines) == 1
                and sum(line.startswith("D5 tariff history:") for line in lines) == 1
                and sum(line.startswith("D5 future rate:") for line in lines) == 1
                and sum(line.startswith("D5 batch rates:") for line in lines) == 1
                and sum(line.startswith("D5 staff draft:") for line in lines) == 1
                and sum(line.startswith("D5 draft starts:") for line in lines) == 1
                and sum(line.startswith("D5 durations:") for line in lines) == 1
                and sum(line.startswith("D5 web lessons:") for line in lines) == 1
                and sum(line.startswith("D5 lesson confirmation:") for line in lines) == 1
                and sum(line.startswith("D5 tariff comparison:") for line in lines) == 1
                and sum(line.startswith("D5 replica:") for line in lines) == 1
                and sum(line.startswith("D5 publisher:") for line in lines) == 1
                and sum(line.startswith("Availability D5: five confirmations, five exact audit/outbox pairs.")
                        for line in facts)==1, f"D5 runtime не подтверждён (код {got.returncode}): {info}")
        profiles = profile_history(db, dotnet, passwords)
    finally:
        bootstrap(db,"отозвать только временные D5 LOGIN", "BEGIN;"+"".join(
            f"ALTER ROLE {actor} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {actor};"
            for actor in LOGIN)+"COMMIT;")
        require(bootstrap(db,"отвязка реквизитов и backend D5",f"""
            SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ({roles})
                AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({roles}));
            """)=="t" and effective(db,contract,d4),"Остались D5 LOGIN/backend или отличается ACL.")
    # Separate offline readers, after the source logins close. Do not log either input.
    markers = [line for line in lines if line.startswith("D5 order backup")]
    match = ORDER_DIGEST.fullmatch(markers[0]) if len(markers) == 1 else None
    require(match, "D5: missing or duplicate order backup evidence.")
    orders = OrderBackup(vault, match[1])
    orders.verify()
    backup = LessonBackup.capture(lessons, lines)
    tab = check_tab_transfer(lines)
    check_tariff_transfer(dotnet, lines)
    print("\n".join([*facts, *parity, *results, TAB_RESULT, OFFLINE_TARIFFS, LIVE_REPLICAS, *profiles]), flush=True)
    return evidence[0], tab, catalog[0], orders, backup


# The D5 fixture adds 257 synthetic capacity pairs and one expired reservation
# without receipts, in addition to the five audited confirmations.
RECOVERY_TABLES = {
    **confirmation.RECOVERY_TABLES,
    "migo_booking.booking": 263,
    "migo_booking.booking_snapshot": 263,
    "migo_booking.snapshot_requirement": 523,
    "migo_booking.allocation": 523,
    "migo_d4_confirm.receipt": 5,
    confirm_effects.AUDIT: 5,
    confirm_effects.OUTBOX: 5,
    "migo_catalog.tenant": None,
    "migo_catalog.venue": None,
    "migo_catalog.resource": None,
    "migo_catalog.resource_venue": None,
    "migo_d5_availability.edition": 22,
    "migo_d5_availability.publication": 22,
    "migo_d5_availability.resource_scope": 43,
    "migo_d5_availability.effective_window": 333,
    PRICE: 2,
    HISTORY: 1,
}


# PG18 pg_get_expr(..., true), independent of the installed policies. A copy
# cannot inherit an already widened policy from the source as its reference.
PRICE_SCOPE = (
    "tenant_id = migo_catalog.tenant_scope() AND venue_id = migo_session_store.scope_uuid('migo.d4_venue_id'::text) "
    "AND principal_id = migo_session_store.scope_uuid('migo.session_subject_id'::text)"
)
PRICE_APPEND = PRICE_SCOPE + (
    " AND (EXISTS ( SELECT\n   FROM migo_d4_confirm.receipt r\n"
    "  WHERE r.tenant_id = service_price.tenant_id AND r.venue_id = service_price.venue_id "
    "AND r.principal_id = service_price.principal_id AND r.booking_id = service_price.booking_id "
    "AND r.snapshot_id = service_price.snapshot_id AND r.operation = 'confirm_booking'::text "
    "AND r.xmin = pg_current_xact_id()::xid))"
)
PRICE_POLICIES = [
    ["d5_price_append", "a", True, ["migo_d4_writer"], None, PRICE_APPEND],
    ["d5_price_read", "r", True, ["migo_d4_writer"], PRICE_SCOPE, None],
]

# pg_get_constraintdef for keys, pg_get_expr for checks. Compare to the expected
# D5 shape before the first dump and on each inspection of the restored copy.
PRICE_KEY = "(tenant_id, venue_id, booking_id, snapshot_id)"
PRICE_CONSTRAINTS = [
    ["d5_price_receipt", "f", f"FOREIGN KEY {PRICE_KEY} REFERENCES migo_d4_confirm.receipt{PRICE_KEY}",
     True, True, False, False, True],
    ["service_price_checksum_check", "c", "checksum ~ '^[0-9A-F]{64}$'::text", True, True, False, False, None],
    ["service_price_payload_check", "c", "octet_length(payload) >= 1 AND octet_length(payload) <= 65536",
     True, True, False, False, None],
    ["service_price_pkey", "p", f"PRIMARY KEY {PRICE_KEY}", True, True, False, False, True],
]
PRICE_ATTRIBUTES = [
    [name, "uuid", True, False, None] if name.endswith("_id") else [name, "text", True, False, True]
    for name in PRICE_COLUMNS.split()
]


def recovery_snapshot(db):
    graph = (ROOT / "infra/stand/d5-recovery.sql").read_text(encoding="utf-8")
    raw = bootstrap(db, "D5 snapshot", confirmation.snapshot_sql(RECOVERY_TABLES, graph))
    snapshot = confirmation.checked_snapshot(raw, availability=True)
    policies = snapshot.pop("pricePolicies", None)
    require(json.dumps(policies) == json.dumps(PRICE_POLICIES), "D5: price policies differ from the PG18 contract.")
    require(json.dumps(snapshot.pop("priceConstraints", None)) == json.dumps(PRICE_CONSTRAINTS),
            "D5: price constraints differ from the PG18 contract.")
    require(json.dumps(snapshot.pop("priceColumns", None)) == json.dumps(PRICE_ATTRIBUTES),
            "D5: price columns differ from the PG18 contract.")
    return snapshot


def verify_price_fixture(payload, receipt, *, west):
    # Independent v1 fixture, not a second pricing engine. Only the offer ID is generated
    # at runtime. The application separately checks it against the original D4 command.
    match = re.search(r'"quote":"([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})"', payload)
    require(match and match[1] != "00000000-0000-0000-0000-000000000000", "D5: missing original offer.")
    minute = 60 * 10_000_000  # .NET UTC ticks
    # 2044-01-15 at 08:05 UTC for Berlin, 14:05 UTC for West.
    start = 644_720_763_000_000_000 if west else 644_720_547_000_000_000
    total, offset = (1800, 0) if west else (1100, 3600)
    edge, end = start + 25 * minute, start + 45 * minute
    document = {
        "format": 1, "tenant": receipt["tenant_id"], "subject": receipt["principal_id"], "venue": receipt["venue_id"],
        "plan": "40000000-0000-0000-0000-000000000026" if west else "40000000-0000-0000-0000-000000000024",
        "tariff": "40000000-0000-0000-0000-000000000025",
        "quote": match[1], "service": {"serviceId": "40000000-0000-0000-0000-000000000021",
                                      "versionId": "40000000-0000-0000-0000-000000000022"},
        "publication": 1,
        "court": {"id": "30000000-0000-0000-0000-000000000001", "before": 300, "after": 600},
        "coach": {"id": "30000000-0000-0000-0000-000000000003", "before": 120, "after": 180},
        "start": start, "end": end, "zone": "UTC" if west else "Europe/Berlin",
        "startOffsetSeconds": offset, "endOffsetSeconds": offset,
        "issued": start - 120 * minute, "checked": start - 120 * minute,
        # West uses the staff lesson page's five-minute quote. Berlin keeps its one-hour offer.
        "expires": start - (115 if west else 60) * minute,
        "currency": "XXX", "base": 1950 if west else total, "discount": 150 if west else None, "total": total,
        "rates": [{"from": start, "to": end, "perHour": 2600}] if west else [
            {"from": start, "to": edge, "perHour": 1200}, {"from": edge, "to": end, "perHour": 1800}],
    }
    require(payload == json.dumps(document, separators=(",", ":")), "D5: unexpected original price document.")
    return match[1]


def verify_recovery(data, expected=None):
    def uid(family, number):
        return f"{family}0000000-0000-0000-0000-{number:012}"

    require(isinstance(data, dict) and data.keys() == RECOVERY_TABLES.keys() | {"guards"}
            and data["guards"] is True, "D5: failed schedule, access or booking guard.")
    for name, count in RECOVERY_TABLES.items():
        rows = data[name]
        require(isinstance(rows, list) and rows and (count is None or len(rows) == count)
                and all(isinstance(row, dict) and row for row in rows), "D5: missing recovery rows.")

    revisions = {(uid(1, tenant), uid(2, site), revision)
                 for tenant, site, last in ((1, 1, 7), (1, 2, 12), (2, 1, 3))
                 for revision in range(1, last+1)}
    publications = data["migo_d5_availability.publication"]
    require(all(type(row.get("revision")) is int for row in publications)
            and {(row.get("tenant_id"), row.get("venue_id"), row["revision"]) for row in publications} == revisions,
            "D5: incomplete publication history.")
    keys = {(uid(1, tenant), uid(2, 1), "fixture-d5-" + name) for tenant, name in (
        (1, "confirmed"), (1, "pause"), (2, "confirmed"), (2, "hold-companion"), (2, "west"))}
    require({(row.get("tenant_id"), row.get("venue_id"), row.get("command_key"))
             for row in data["migo_d4_confirm.receipt"]} == keys, "D5: wrong receipt scope or intent.")
    confirm_effects.verify_pairs(data)
    quotes = set()
    for tenant, key in ((1, "fixture-d5-confirmed"), (2, "fixture-d5-west")):
        original, = [r for r in data["migo_d4_confirm.receipt"]
                     if r["tenant_id"] == uid(1, tenant) and r["command_key"] == key]
        rows = [p for p in data[PRICE] if p.get("tenant_id") == original["tenant_id"]]
        require(len(rows) == 1, "D5: expected one price per club.")
        price, = rows
        payload = price.get("payload")
        require(set(price) == set(PRICE_COLUMNS.split())
                and all(price[k] == original.get(k) for k in (*confirm_effects.IDENTITY, "principal_id"))
                and price["principal_id"] == uid(3, 6)
                and isinstance(payload, str) and 0 < len(payload.encode("utf-8")) <= 65536
                and price["checksum"] == sha256((f"service-price:v1\n{key}\n" + payload).encode("utf-8"))
                .hexdigest().upper(), "D5: stored price detached from its receipt or original document.")
        quotes.add(verify_price_fixture(payload, original, west=tenant == 2))
    require(len(quotes) == 2, "D5: expected independent offers for both clubs.")
    if expected is not None:
        require(json.dumps(data, sort_keys=True) == json.dumps(expected, sort_keys=True),
                "D5: restored or original values changed.")


DECISIONS = "D5 advisory: 34 exact decisions on one clean backend."


def restored_read_enabled():
    return (os.environ.get("GITHUB_ACTIONS") == "true" and os.environ.get("GITHUB_REPOSITORY") == "Xsenus/MiGO"
            and os.environ.get("GITHUB_EVENT_NAME") == "pull_request" and os.environ.get("GITHUB_WORKFLOW") == "Stand")


def history_percentiles(line):
    # Only bounded aggregate microseconds can leave the read-only process.
    triple = r"([1-9][0-9]{0,7})/([1-9][0-9]{0,7})/([1-9][0-9]{0,7})"
    values = re.fullmatch(re.escape(DIRECTORY_TIMES) + " ".join([triple] * 3), line)
    require(values, "D5: missing or invalid read timings.")
    numbers = tuple(map(int, values.groups()))
    groups = tuple(numbers[i:i+3] for i in (0, 3, 6))
    require(all(p50 <= p95 <= p99 <= 15_000_000 for p50, p95, p99 in groups),
            "D5: invalid read percentiles.")
    return groups


RESTORED_LESSON = "D5 restored lessons: independent results checked first, protected journal and fresh D2 access, later journal refused after one match, same path retried, receipt matched by court time and ID at 1800, read only."


def read_restored(db, dotnet, evidence):
    # The caller has verified the separate PG18 cluster, closed role graph and full D5 image.
    require(restored_read_enabled(), "D5 copy read requires the disposable Stand workflow.")
    require(isinstance(evidence, tuple) and len(evidence) == 5 and all(isinstance(item, str) for item in evidence[:3])
            and RECEIPT_EVIDENCE.fullmatch(evidence[0]) and TAB_EVIDENCE.fullmatch(evidence[1])
            and DIRECTORY_EVIDENCE.fullmatch(evidence[2]) and isinstance(evidence[3], OrderBackup)
            and isinstance(evidence[4], LessonBackup), "D5: missing independent recovery evidence.")
    orders, lessons = evidence[3:]
    orders.verify()
    lessons.verify()

    def validate(lines):
        require(len(lines) == 9 and lines[:-1] ==
                [DECISIONS, *evidence[:3], RESTORED_PRICE, RESTORED_CHOICE, RESTORED_HISTORY, RESTORED_ORDERS],
                "D5: restored availability or receipt not confirmed.")
        orders.verify()
        lessons.verify()
        return history_percentiles(lines[-1])

    def release(lines):
        validate(lines)
        return f"{lessons.folder.name} {lessons.marker}"

    names = quoted_roles(LOGIN)
    closed = f"""
        SELECT (SELECT count(*)=2 AND bool_and(NOT rolcanlogin AND rolpassword IS NULL
                    AND NOT has_database_privilege(oid,'migo_stand','CONNECT'))
                FROM pg_authid WHERE rolname IN ({names}))
           AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({names}))
           AND NOT EXISTS (SELECT FROM pg_db_role_setting s JOIN pg_roles r ON r.oid=s.setrole
                           WHERE r.rolname IN ({names}));
    """
    require(bootstrap(db, "D5 closed before read", closed) == "t", "D5: expected clean roles before read.")
    passwords = [secrets.token_hex(24) for _ in LOGIN]
    try:
        bootstrap(db, "temporary read-only D5 login", "BEGIN;" + "".join(
            f"ALTER ROLE {actor} IN DATABASE migo_stand SET default_transaction_read_only = on;"
            f"ALTER ROLE {actor} LOGIN PASSWORD '{secret}'; GRANT CONNECT ON DATABASE migo_stand TO {actor};"
            for actor, secret in zip(LOGIN, passwords, strict=True)) + "COMMIT;")
        got = run_joint([dotnet, SCHEDULE_READ_PROBE, "--read-restored-availability", db.socket],
                        cwd=ROOT, env={**db.env, "MIGO_D5_ORDER_VAULT": orders.vault.name,
                                       "MIGO_D5_ORDER_DIGEST": orders.digest},
                        credentials="\n".join(passwords) + "\n", release=release)
        lines = got.stdout.splitlines()
        require(got.returncode == 0 and not got.stderr and len(lines) == 10 and lines[-1] == RESTORED_LESSON,
                "D5: joint lesson recovery not confirmed.")
        return validate(lines[:-1])
    finally:
        bootstrap(db, "revoke D5 copy login", "BEGIN;" + "".join(
            f"ALTER ROLE {actor} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {actor};"
            f"ALTER ROLE {actor} IN DATABASE migo_stand RESET default_transaction_read_only;"
            for actor in LOGIN) + "COMMIT;")
        require(bootstrap(db, "D5 closed after read", closed) == "t", "D5: leftover copy session or settings.")


def restore_availability(source, contract, d4, *, dotnet=None, evidence=None):
    d2 = json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
    roles = confirmation.recovery_roles(d2)
    roles["offlineRoles"].append(GUARD)

    def inspect(db, expected):
        # D5 adds scoped rights to the D4 writer. Check the exact union, never the D4-only grants.
        require(effective(db, contract, d4), "D5: unexpected writer or reader permissions.")
        data = recovery_snapshot(db)
        verify_recovery(data, expected)
        return data

    if dotnet and restored_read_enabled():
        timings = []
        confirmation.restore_closed(source, roles, d2, inspect,
                                    read_copy=lambda target: timings.append(read_restored(target, dotnet, evidence)))
        require(len(timings) == 1, "D5: expected one set of read measurements after restore.")
        print(DIRECTORY_TIMES + " ".join("/".join(map(str, group)) for group in timings[0]), flush=True)
        result = (f"34 advisory decisions repeated in a new read-only process. {RESTORED_PRICE} {RESTORED_CHOICE} "
                  f"{RESTORED_HISTORY} {RESTORED_ORDERS} {RESTORED_LESSON} Both displayed offers, full price histories and three receipts matched the source. "
                  "D2 partition and full tab reply matched independently. "
                  "Server directory reloaded, both clubs, all three selections and both receipts matched. "
                  f"Both logins closed, {len(RECOVERY_TABLES)} tables unchanged.")
    else:
        confirmation.restore_closed(source, roles, d2, inspect)
        result = "No application login on the restored PG18."
    print("Availability recovery D5: 22 editions, 43 resource scopes, 333 windows, 5 receipt/audit/outbox sets. "
          "Price policies, placement, occupancy and trigger definitions verified. "
          f"Two revoked sessions and one released allocation preserved. Both v1 price fixtures matched. {result} "
          "Separate copy and archive removed.", flush=True)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args=parser.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0 or not MIGRATOR.is_file()
        or not SCHEDULE_READ_PROBE.is_file()):
        parser.error("Нужны непривилегированный Linux, PG18 и Release мигратора/пробы.")

    if not restored_read_enabled():
        parser.error("D5 с проверкой типов разрешён только на одноразовой PostgreSQL 18 в Stand GitHub Actions.")

    def interrupted(_signal,_frame):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM,interrupted)
    try:
        contract=json.loads(MANIFEST.read_text(encoding="utf-8"))
        d4=json.loads(D4_CONTRACT.read_text(encoding="utf-8"))
        require(contract["version"]==1 and contract["standOnly"] and contract["postgresMajor"]==18
                and contract["bridge"]["owner"]==GUARD,"Неизвестный D5 manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location=Path(folder)
            db=Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                cluster_marker(db)
                db.bootstrap()
                db.migrate(args.dotnet,MIGRATOR,prove_failure=False)
                apply_catalog(db,args.dotnet)
                fixtures(db)
                # Only this disposable D5 fixture has a second Berlin court. No availability
                # or booking is allocated to it. The shared catalog and D6 fixtures stay intact.
                extra_court = "30000000-0000-0000-0000-000000000005"
                owner_sql(db, "второй корт для смены порядка в D5", f"""
                    INSERT INTO migo_catalog.resource (tenant_id,id,kind,court_venue_id)
                        VALUES ('{A}','{extra_court}','court','{A1}');
                    INSERT INTO migo_catalog.resource_venue (tenant_id,venue_id,resource_id,kind)
                        VALUES ('{A}','{A1}','{extra_court}','court');
                """, tenant=A)
                migrate(db,args.dotnet,reject=True)
                require(bootstrap(db,"отказ без D4","SELECT to_regnamespace('migo_d5_availability') IS NULL;")=="t",
                        "D5 создала схему до prerequisite.")
                verify_migrations(db,args.dotnet)
                migrate(db,args.dotnet)
                migrate(db,args.dotnet)
                apply_hold(db,args.dotnet) # D5 продолжает работать при явной установке D6A над книгой.
                verify_confirm_profile(db,args.dotnet) # Уже установленный D4 повторно разрешён после защитного D6 Up.
                apply_promotion(db,args.dotnet) # Обычный D4/D5 Confirm также должен работать после D6B1.
                apply_holder(db,args.dotnet) # D4 direct Confirm остаётся без holder и на этой версии.
                verify_confirm_profile(db,args.dotnet)
                require(bootstrap(db,"deferred exact confirmed-only D4 receipt", """
                    SELECT condeferred AND condeferrable AND convalidated
                    FROM pg_constraint WHERE conrelid='migo_d4_confirm.receipt'::regclass AND conname='d6_receipt_requires_confirmed';
                """)=="t","D6 не защитил success receipt существующего D4.")

                require(bootstrap(db,"D5 separate history и FORCE RLS",f"""
                    SELECT (SELECT array_agg("MigrationId") FROM {HISTORY})=ARRAY['{VERSION}']::varchar[]
                       AND (SELECT count(*)=4 AND bool_and(relrowsecurity AND relforcerowsecurity
                                                          AND pg_get_userbyid(relowner)='migo_owner')
                            FROM pg_class WHERE relkind='r' AND relnamespace='migo_d5_availability'::regnamespace)
                       AND to_regnamespace('migo_d5_bridge') IS NULL
                       AND NOT has_schema_privilege('migo_api','migo_d5_availability','USAGE,CREATE');
                    """)=="t","История/ACL D5 не соответствуют versioned opt-in.")
                print("Availability D5: missing prerequisite denied; independent idempotent Up, FORCE RLS, no runtime grants.",flush=True)
                setup_d2(db)
                setup_d4_writer(db)
                require(manifest_matches(db,json.loads(D2_CONTRACT.read_text(encoding="utf-8"))) and check_manifest(db,d4),
                        "D2/D4 fixture gates failed before D5.")
                install_bridge(db,contract)
                require(effective(db,contract,d4) and not effective(db,contract,d4,drift=
                    "GRANT SELECT (booking_id) ON migo_booking.allocation TO migo_d5_reader_guard;")
                    and effective(db,contract,d4),"Точные D5 definer/overlay grants или fail-closed drift не подтверждены.")
                print("Availability D5: exact D4 extension/NOLOGIN manifest, unwanted occupancy booking ID grant rejected.",flush=True)
                install_placement(db)
                contract = typed_contract(contract)
                require(effective(db, contract, d4)
                        and not effective(db, contract, d4, drift=
                            f"REVOKE SELECT (kind) ON migo_catalog.resource_venue FROM {GUARD};")
                        and not effective(db, contract, d4, drift=f"REVOKE EXECUTE ON FUNCTION {PLACEMENT} FROM {WRITER};")
                        and effective(db, contract, d4), "D5: typed placement ACL mismatch.")
                print("D5 placement ACL: kind for the NOLOGIN guard only, scoped boolean for D4, "
                      "both missing privileges detected.", flush=True)
                # Ordinary D4 confirmations only. Do not install this in any enrolled hold profile.
                confirm_effects.install(db)
                require(manifest_matches(db,json.loads(D2_CONTRACT.read_text(encoding="utf-8")))
                        and effective(db,contract,d4), "D4 recorder changed D2 or D5 grants.")
                contract = install_prices(db, contract)
                require(effective(db, contract, d4) and manifest_matches(db, json.loads(D2_CONTRACT.read_text(encoding="utf-8")))
                        and not effective(db, contract, d4, drift=f"REVOKE INSERT (payload) ON {PRICE} FROM {WRITER};")
                        and not effective(db, contract, d4, drift=f"REVOKE SELECT (checksum) ON {PRICE} FROM {WRITER};")
                        and effective(db, contract, d4), "Unexpected D5 price permissions.")
                with tempfile.TemporaryDirectory(prefix="migo-d5-orders-") as directory, \
                        tempfile.TemporaryDirectory(prefix="migo-d5-lessons-") as lessons:
                    vault = Path(directory)
                    evidence = run(db,args.dotnet,contract,d4,vault,Path(lessons))
                    check_order_tool(args.dotnet, evidence[3])
                    confirm_effects.check_recorder(db)
                    confirm_effects.check_source(db, with_availability=True)
                    restore_availability(db,contract,d4,dotnet=args.dotnet,evidence=evidence)
                require(not vault.exists(), "D5: separate order backup was not removed.")
                require(not Path(lessons).exists(), "D5: private lesson storage was not removed.")
                print("D5 separate lesson backup and temporary key ring removed.", flush=True)
                print("D5 separate order backup removed.", flush=True)
        require(not location.exists(),"Временный D5 кластер не удалён.")
        print("Availability D5: fixture LOGIN/backends closed and disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
