"""Сохранённая квитанция C3, loopback C4, отдельный joined EF + raw процесс C5."""

import json
import secrets
import subprocess

from run_stand import ROOT
from persistent_move_restore_proof import verify_joined_restore, with_effect_snapshot

SEED = ROOT / "infra/stand/c3-receipt-fixture.sql"


def intent_check(*, control=None):
    # Каноническое намерение v1 независимо от кода API. В вывод попадает только результат сравнения.
    # Для отрицательного контроля меняется один байт одной квитанции только в проекции SELECT.
    value = {
        None: "fingerprint",
        "c2": """CASE WHEN command_key='c2-write-first' THEN
                    set_byte(fingerprint,0,get_byte(fingerprint,0) # 1) ELSE fingerprint END""",
        "c3": """CASE WHEN command_key='MiGO_fixture_Move' AND tenant_id='10000000-0000-0000-0000-000000000001'
                    THEN set_byte(fingerprint,31,get_byte(fingerprint,31) # 1) ELSE fingerprint END""",
    }[control]
    return rf"""
        SELECT bool_and((
            operation='move_booking_item' AND {value} = sha256(convert_to(format(
                E'move_booking_item:v1\nVenue=%s\nBooking=%s\nItem=%s\nRevision=%s\n',
                venue_id,booking_id,item_id,resulting_revision-1), 'UTF8'))
        ) IS TRUE)
        FROM migo_c3_receipt.move_receipt
    """


def verify_move_receipt(db, dotnet, probe, resolve_password, writer_password, revoker_a_password, revoker_b_password):
    db.bootstrap_sql(f"""
        BEGIN;
        SET LOCAL ROLE migo_owner;
        {SEED.read_text(encoding="utf-8")}
        COMMIT;
        """)

    def invoke(mode, passwords):
        return subprocess.run(
            [dotnet, probe, mode, db.socket], cwd=ROOT, env=db.env,
            input="\n".join(passwords) + "\n", text=True, capture_output=True, timeout=24,
        )

    def run(mode, phrase, passwords):
        result = invoke(mode, passwords)
        safe_line = next((line for line in result.stdout.splitlines() if line.startswith(phrase)), None)
        if result.returncode or safe_line is None:
            error = next((line for line in result.stderr.splitlines()
                          if line.startswith("Persistent receipt: ") and len(line) <= 190), "без безопасного сообщения")
            raise RuntimeError(f"Проба Move не подтверждена ({mode}, код {result.returncode}): {error}")
        return safe_line

    credentials = [resolve_password, writer_password, db.owner_password]
    commit = run("--commit-move-receipt", "Persistent receipt 105-05C3: actual COMMIT;", credentials)
    # Нет передачи ответа, process state или descriptor предыдущей транзакции.
    replay = run("--reconcile-move-receipt", "Persistent receipt 105-05C3: second process", [*credentials, revoker_a_password])
    snapshot = f"""
        SELECT json_build_object(
          'verified_intents', ({intent_check()}),
          'inherited', ARRAY(SELECT json_build_array(tenant_id,venue_id,principal_id,item_id,
                                                     resulting_revision,operation,command_key)
              FROM migo_c3_receipt.move_receipt WHERE booking_id='40000000-0000-0000-0000-000000000006'),
          'bookings', ARRAY(SELECT json_build_array(tenant_id::text,venue_id::text,item_id::text,revision)
              FROM migo_c1_read.booking WHERE id='40000000-0000-0000-0000-000000000007' ORDER BY tenant_id,venue_id),
          'receipts', ARRAY(SELECT json_build_array(tenant_id::text,venue_id::text,principal_id::text,item_id::text,
                                                     resulting_revision,operation,command_key,octet_length(fingerprint))
              FROM migo_c3_receipt.move_receipt WHERE booking_id='40000000-0000-0000-0000-000000000007'
              ORDER BY tenant_id,venue_id,principal_id,command_key COLLATE "C"),
          'all_receipts', (SELECT count(*) FROM migo_c3_receipt.move_receipt),
          'audit', ARRAY(SELECT json_build_array(tenant_id::text,venue_id::text,booking_id::text,
                                                 booking_revision,event_kind,event_version)
              FROM migo_c7_effect.audit_transition ORDER BY tenant_id,venue_id,booking_id,booking_revision),
          'outbox', ARRAY(SELECT json_build_array(tenant_id::text,venue_id::text,booking_id::text,
                                                 booking_revision,event_kind,event_version)
              FROM migo_c7_effect.outbox_event ORDER BY tenant_id,venue_id,booking_id,booking_revision)
        );
        """

    def scope(tenant, venue):
        return [f"10000000-0000-0000-0000-{tenant:012d}", f"20000000-0000-0000-0000-{venue:012d}"]

    def item(number):
        return f"60000000-0000-0000-0000-{number:012d}"

    principal = "30000000-0000-0000-0000-000000000007"
    expected = {
        "verified_intents": True,
        "inherited": [[*scope(2, 1), "30000000-0000-0000-0000-000000000006",
                       item(5), 2, "move_booking_item", "c2-write-first"]],
        "all_receipts": 3,  # одна сохранённая команда C2 плюс две команды к карточке C3
        "bookings": [[*scope(1, 1), item(2), 2], [*scope(1, 2), item(3), 1], [*scope(2, 1), item(5), 2]],
        "receipts": [[*scope(t, 1), principal, item(i), 2, "move_booking_item", "MiGO_fixture_Move", 32]
                     for t, i in [(1, 2), (2, 5)]],
    }
    if json.loads(db.bootstrap_sql(snapshot)) != with_effect_snapshot(expected):
        raise RuntimeError("Независимый итог C3 не подтвердил ровно две сохранённые операции и неизменность A2.")
    for control in ("c2", "c3"):
        if db.bootstrap_sql(intent_check(control=control) + ";") != "f":
            raise RuntimeError(f"Контроль {control} не обнаружил замену байта в квитанции той же длины.")
    print("Persistent receipt 105-05C3: full intent check rejects same-length changes to C2 and C3.", flush=True)
    print(commit, flush=True)
    print(replay, flush=True)
    print("Persistent receipt 105-05C3: independent snapshot: exactly two C3 receipts and one inherited C2 receipt.", flush=True)

    aborted = run("--abort-move-request", "Persistent receipt 105-05C4: loopback TCP RST", credentials)
    expected["bookings"][-1] = [*scope(2, 1), item(4), 3]
    expected["receipts"].append([*scope(2, 1), principal, item(4), 3, "move_booking_item", "fixture-request-abort", 32])
    expected["all_receipts"] = 4  # C2 + обе C3 + одна явная C4, несмотря на прерванный первый POST
    if json.loads(db.bootstrap_sql(snapshot)) != with_effect_snapshot(expected):
        raise RuntimeError("Независимый итог C4 не подтвердил ровно один явный POST и сохранение C3.")
    print(aborted, flush=True)
    print("Persistent receipt 105-05C4: independent snapshot: one additional receipt and revision only after explicit POST.",
          flush=True)

    joined = run("--join-ef-move", "Persistent receipt 105-05C5: one EF CAS and raw receipt", credentials)
    expected["bookings"][0] = [*scope(1, 1), item(1), 3]
    expected["bookings"][-1] = [*scope(2, 1), item(5), 4]
    peer = "30000000-0000-0000-0000-000000000008"
    expected["receipts"].extend([
        [*scope(1, 1), peer, item(1), 3, "move_booking_item", "fixture-ef-a", 32],
        [*scope(2, 1), principal, item(5), 4, "move_booking_item", "fixture-ef-b", 32],
    ])
    expected["receipts"].sort(key=lambda row: (row[0], row[1], row[2], row[6]))
    expected["all_receipts"] = 6  # C2 + 2 C3 + C4 + 2 C5; stale, FK и rejected COMMIT ничего не добавляют
    if json.loads(db.bootstrap_sql(snapshot)) != with_effect_snapshot(expected):
        raise RuntimeError("Независимый итог C5 не подтвердил два EF CAS/квитанции, неизменность A2 и отсутствие частичных записей.")
    print(joined, flush=True)
    print("Persistent receipt 105-05C5: independent snapshot: two new durable receipts only; no stale, FK or rejected-commit rows.",
          flush=True)

    verify_joined_restore(db, dotnet, probe, snapshot, expected)

    # C6 уже независимо подтвердил, что после записи в копии этот source не изменился.
    password = secrets.token_hex(24)
    try:
        db.bootstrap_sql(f"ALTER ROLE migo_c7_reader LOGIN PASSWORD '{password}';")
        c7 = verified_move_race(invoke("--joined-move-effects", [*credentials, password]))
        expected["bookings"][-1] = [*scope(2, 1), item(4), 5]
        expected["receipts"].append([*scope(2, 1), principal, item(4), 5, "move_booking_item", "fixture-c7-b", 32])
        expected["receipts"].sort(key=lambda row: (row[0], row[1], row[2], row[6]))
        expected["all_receipts"] += 1
        if json.loads(db.bootstrap_sql(snapshot)) != with_effect_snapshot(expected):
            raise RuntimeError("Независимый итог C7 не подтвердил точную пару audit/outbox для каждого committed перехода.")
        print(c7, flush=True)
    finally:
        db.bootstrap_sql("ALTER ROLE migo_c7_reader NOLOGIN PASSWORD NULL;")
        if db.bootstrap_sql("""
            SELECT EXISTS (SELECT FROM pg_authid WHERE rolname='migo_c7_reader' AND NOT rolcanlogin AND rolpassword IS NULL)
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename='migo_c7_reader');
            """) != "t":
            raise RuntimeError("Не закрыт временный читатель C7.")
    print("Persistent receipt 105-05C7: independent exact audit/outbox tuples for all committed transitions; reader LOGIN removed.",
          flush=True)

    # PID передаётся только через файл 0600 внутри одноразового Unix-каталога, не через CI.
    pid_path = db.socket / "c8-writer-pid"
    if pid_path.exists() or pid_path.is_symlink():
        raise RuntimeError("C8 требуется свежий закрытый служебный файл.")
    try:
        dropped = run("--drop-http-move-ack", "Persistent receipt 105-05C8: actual COMMIT independently visible",
                      credentials)
        expected["bookings"][-1] = [*scope(2, 1), item(5), 6]
        expected["receipts"].append([*scope(2, 1), principal, item(5), 6, "move_booking_item", "fixture-http-ack", 32])
        expected["receipts"].sort(key=lambda row: (row[0], row[1], row[2], row[6]))
        expected["all_receipts"] += 1
        if json.loads(db.bootstrap_sql(snapshot)) != with_effect_snapshot(expected):
            raise RuntimeError("C8 после первого процесса не подтвердил один устойчивый эффект без HTTP ответа.")
        recovered = run("--recover-http-move-ack", "Persistent receipt 105-05C8: second process and distinct clean writer PID",
                        [*credentials, revoker_b_password])
        if json.loads(db.bootstrap_sql(snapshot)) != with_effect_snapshot(expected) or db.bootstrap_sql("""
            SELECT NOT active FROM migo_c1_read.membership
            WHERE tenant_id='10000000-0000-0000-0000-000000000002' AND account_id='30000000-0000-0000-0000-000000000007';
            """) != "t":
            raise RuntimeError("C8 сверка/повтор изменили durable снимок или не сохранили ожидаемый отзыв.")
        print(dropped, flush=True)
        print(recovered, flush=True)
    finally:
        pid_path.unlink(missing_ok=True)
    print("Persistent receipt 105-05C8: independent exact snapshot unchanged by recovery/replay; evidence file removed.",
          flush=True)


def verified_move_race(result):
    # Старый бинарник без параллельных команд выдаёт тот же префикс и тот же итоговый снимок.
    expected = ("Persistent receipt 105-05C7: four rows share one PostgreSQL PID/XID; "
                "pending invisible to independent scoped LOGIN, server rejected COMMIT rolls back all, "
                "actual session expiry after all four writes yields PostWriteAccessDenied and full rollback, "
                "one fresh COMMIT, three concurrent writers waited; exact replay, intent conflict and stale revision "
                "verified, no extra effects, RLS and durable dedup verified.")
    if result.returncode or result.stdout.splitlines() != [expected]:
        raise RuntimeError(f"C7 не подтвердил параллельные переносы (код {result.returncode}).")
    return expected
