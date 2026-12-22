using MiGO.Stand;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal static class D3BookingLedgerProof
{
    private static readonly FixtureScope A1 = new(Id(1, 1), Id(2, 1));
    private static readonly FixtureScope A2 = new(Id(1, 1), Id(2, 2));
    private static readonly FixtureScope B1 = new(Id(1, 2), Id(2, 1));
    private static readonly Guid Court1 = Id(3, 1);
    private static readonly Guid Court2 = Id(3, 2);
    private static readonly Guid Coach = Id(3, 3);
    private static readonly Guid OnlyB = Id(3, 4);
    private static readonly DateTimeOffset Day = new(2041, 1, 28, 0, 0, 0, TimeSpan.Zero);

    internal static async Task<int> RunAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var writerPassword = await Console.In.ReadLineAsync();
        var observerPassword = await Console.In.ReadLineAsync();
        if (!StandSocket.IsPassword(writerPassword) || !StandSocket.IsPassword(observerPassword))
            return 2;

        var stage = "ограниченные backend";
        try
        {
            // Искусственная карта: разные UUID могут образовать противоположный порядок одинаковых lock IDs.
            var mapped = new Dictionary<Guid, int> { [Court1] = 17, [Court2] = -5, [Coach] = -5, [OnlyB] = 17 };
            Require(D3FixtureLedgerWriter.OrderedLockKeys(new[] { Court1, Coach, OnlyB }.Select(id => mapped[id]))
                        .SequenceEqual([-5,17]) &&
                    D3FixtureLedgerWriter.OrderedLockKeys(new[] { Court2, OnlyB, Coach }.Select(id => mapped[id]))
                        .SequenceEqual([-5,17]),
                "Разные ресурсы с синтетической коллизией должны брать каждый actual lock в одном порядке.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var ct = deadline.Token;
            await using var writer = Source(socket, "migo_d3_writer", writerPassword!);
            await using var admin = Source(socket, "migo_bootstrap", observerPassword!);
            await using var winner = await writer.OpenConnectionAsync(ct);
            await using var loser = await writer.OpenConnectionAsync(ct);
            await using var observe = await admin.OpenConnectionAsync(ct);
            await VerifyIdentityAsync(winner, socket.Run, "migo_d3_writer", ct);
            await VerifyIdentityAsync(loser, socket.Run, "migo_d3_writer", ct);
            await VerifyIdentityAsync(observe, socket.Run, "migo_bootstrap", ct);
            Require(new[] { winner.ProcessID, loser.ProcessID, observe.ProcessID }.Distinct().Count() == 3,
                "Нужны три независимых PostgreSQL backend.");

            stage = "RLS без контекста и при подменённом tenant";
            await RejectAsync(winner, "42501", [], async tx =>
            {
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(winner, tx, A1, Request(11, 10, Court1), ct);
            }, ct);
            await RejectAsync(winner, "42501", [], async tx =>
            {
                await D3FixtureLedgerWriter.SetScopeAndLockAsync(winner, tx, A1, Request(12, 10, Court1), ct);
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(winner, tx, B1, Request(12, 10, Court1), ct);
            }, ct);
            Require(await CountAsync(observe, A1, Request(11, 10, Court1), ct) == default &&
                    await CountAsync(observe, B1, Request(12, 10, Court1), ct) == default,
                "RLS-отказ не должен оставить ни одного факта.");

            stage = "две конкурирующие транзакции";
            var first = Request(1, 10, Court1, Coach, courtAfter: 600, coachBefore: 120);
            var raceLoser = first with { Booking = Id(4, 2), Snapshot = Id(5, 2),
                Court = Res(2, 1, Court1, 0, 600), Coach = Res(2, 2, Coach, 120, 0) };
            var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = D3FixtureLedgerWriter.ConfirmAsync(winner, A1, first, ct, async token =>
            {
                inserted.SetResult();
                await release.Task.WaitAsync(token);
            });
            try
            {
                Require(await Task.WhenAny(inserted.Task, active).WaitAsync(ct) == inserted.Task,
                    "Первая попытка не дошла до пары перед COMMIT.");
                var contending = D3FixtureLedgerWriter.ConfirmAsync(loser, A1, raceLoser, ct);
                await ObserveWaitAsync(observe, loser.ProcessID, winner.ProcessID, contending, ct);
                Require(await CountAsync(observe, A1, first, ct) == default &&
                        await CountAsync(observe, A1, raceLoser, ct) == default,
                    "Незавершённая пара должна быть невидима для другого backend.");
                release.SetResult();
                Require(await active is { Confirmed: true, InsertedCourt: true } &&
                        await contending is { Confirmed: false, InsertedCourt: false },
                    "Ровно один реальный COMMIT и один named 23P01 на занятом корте.");
            }
            finally
            {
                release.TrySetResult();
            }
            Require(await CountAsync(observe, A1, raceLoser, ct) == default, "Проигравший оставил частичные записи.");

            stage = "канонический тренер поперёк площадок и буфер";
            var otherSite = Request(3, 10, Court2, Coach);
            Require(await D3FixtureLedgerWriter.ConfirmAsync(loser, A2, otherSite, ct) is
                        { Confirmed: false, InsertedCourt: true } && await CountAsync(observe, A2, otherSite, ct) == default,
                "Канонический тренер A1/A2 должен дать 23P01 второй строки и убрать root/snapshot/корт.");
            var freeCourt = Request(4, 10, Court2);
            Require(await D3FixtureLedgerWriter.ConfirmAsync(loser, A2, freeCourt, ct) is { Confirmed: true },
                "Чистый A2 корт должен быть свободен после отката пары.");

            var insideBuffer = Request(5, 11, Court1);
            Require(await D3FixtureLedgerWriter.ConfirmAsync(loser, A1, insideBuffer, ct) is { Confirmed: false } &&
                    await CountAsync(observe, A1, insideBuffer, ct) == default,
                "Смежность игрового времени не должна обходить 600-секундный буфер.");
            var adjacent = Request(6, 11, Court1) with { Start = first.End.AddMinutes(10), End = Day.AddHours(12).AddMinutes(10) };
            Require(await D3FixtureLedgerWriter.ConfirmAsync(loser, A1, adjacent, ct) is { Confirmed: true } &&
                    await D3FixtureLedgerWriter.ConfirmAsync(loser, B1, first, ct) is { Confirmed: true },
                "Точная смежность полного [) и B с теми же локальными ID должны пройти.");

            stage = "неполная пара, неверный ресурс/площадка/snapshot и границы";
            var partial = Request(7, 15, Court1, Coach);
            var partialWritten = false;
            await RejectAsync(loser, "23503", ["d3_coach_required"], async tx =>
            {
                await D3FixtureLedgerWriter.SetScopeAndLockAsync(loser, tx, A1, partial, ct);
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(loser, tx, A1, partial, ct);
                await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, A1, partial, partial.Court, "court", ct);
                partialWritten = true;
                await tx.CommitAsync(ct);
            }, ct);
            Require(partialWritten && await CountAsync(observe, A1, partial, ct) == default,
                "Корт записан внутри tx, но неполная пара обязана отказать только на COMMIT, без остатков.");
            var unfilled = Request(15, 15, Court1, Coach);
            var requirementWritten = false;
            await RejectAsync(loser, "23503", ["d3_requirement_filled"], async tx =>
            {
                await D3FixtureLedgerWriter.SetScopeAndLockAsync(loser, tx, A1, unfilled, ct);
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(loser, tx, A1, unfilled, ct);
                await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, A1, unfilled, unfilled.Court, "court", ct);
                await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, A1, unfilled, unfilled.Coach!.Value, "coach", ct,
                    requirementOnly: true);
                requirementWritten = true;
                await tx.CommitAsync(ct);
            }, ct);
            Require(requirementWritten && await CountAsync(observe, A1, unfilled, ct) == default,
                "Объявленное, но не выданное требование должно целиком отклониться на COMMIT.");
            var extra = Request(18, 15, Court1);
            await RejectAsync(loser, "23503", ["d3_coach_only_if_required"], async tx =>
            {
                await D3FixtureLedgerWriter.SetScopeAndLockAsync(loser, tx, A1, extra, ct);
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(loser, tx, A1, extra, ct);
                await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, A1, extra, extra.Court, "court", ct);
                await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, A1, extra, Res(18, 2, Coach, 0, 0), "coach", ct);
            }, ct);
            Require(await CountAsync(observe, A1, extra, ct) == default,
                "Лишний тренер у court-only не должен оставить корт или снимок.");
            await InvalidResourceAsync(B1 with { Venue = A2.Venue }, Request(16, 15, Court1), ["d3_snapshot_venue"]);
            await InvalidResourceAsync(A1, Request(8, 15, Court1, OnlyB), ["d3_typed_resource","d3_resource_placement"]);
            await InvalidResourceAsync(A2, Request(9, 15, Court1), ["d3_resource_placement"]);
            await InvalidResourceAsync(A1, Request(10, 15, Coach), ["d3_typed_resource"]);
            var wrongWindow = Request(13, 15, Court1);
            await RejectAsync(loser, "23503", ["d3_exact_requirement"], async tx =>
            {
                await D3FixtureLedgerWriter.SetScopeAndLockAsync(loser, tx, A1, wrongWindow, ct);
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(loser, tx, A1, wrongWindow, ct);
                await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, A1, wrongWindow, wrongWindow.Court, "court", ct,
                    wrongRange: true);
            }, ct);
            var wrongSnapshot = Request(17, 15, Court1);
            await RejectAsync(loser, "23503", ["d3_allocation_snapshot_scope", "d3_exact_requirement"], async tx =>
            {
                await D3FixtureLedgerWriter.SetScopeAndLockAsync(loser, tx, A1, wrongSnapshot, ct);
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(loser, tx, A1, wrongSnapshot, ct);
                await using var q = new NpgsqlCommand("""
                    INSERT INTO migo_booking.allocation
                       (tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
                    VALUES (@tenant,@id,@venue,@resource,'court',tstzrange(@lo,@hi,'[)'),
                            'confirmed',@booking,@foreign,@requirement)
                    """, loser, tx);
                q.Parameters.AddWithValue("tenant", A1.Tenant);
                q.Parameters.AddWithValue("venue", A1.Venue);
                q.Parameters.AddWithValue("id", wrongSnapshot.Court.Allocation);
                q.Parameters.AddWithValue("resource", Court1);
                q.Parameters.AddWithValue("lo", wrongSnapshot.Start);
                q.Parameters.AddWithValue("hi", wrongSnapshot.End);
                q.Parameters.AddWithValue("booking", wrongSnapshot.Booking);
                q.Parameters.AddWithValue("foreign", first.Snapshot);
                q.Parameters.AddWithValue("requirement", first.Court.Requirement);
                await q.ExecuteNonQueryAsync(ct);
            }, ct);
            var closed = Request(14, 15, Court1);
            await RejectAsync(loser, "23514", ["d3_game_window"], async tx =>
            {
                await D3FixtureLedgerWriter.SetScopeAndLockAsync(loser, tx, A1, closed, ct);
                await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(loser, tx, A1, closed, ct, gameBounds: "[]");
            }, ct);

            // Отказ на отдельную попытку переписать уже сохранённый snapshot, даже обычным DML владельца.
            await RejectAsync(observe, "23514", ["d3_immutable_fact"], async tx =>
            {
                await using var q = new NpgsqlCommand("""
                    SET LOCAL ROLE migo_owner;
                    SELECT set_config('migo.tenant_id',@scope,true);
                    UPDATE migo_booking.booking_snapshot SET version=2 WHERE tenant_id=@tenant AND booking_id=@id
                    """, observe, tx);
                q.Parameters.AddWithValue("scope", A1.Tenant.ToString("D"));
                q.Parameters.AddWithValue("tenant", A1.Tenant);
                q.Parameters.AddWithValue("id", first.Booking);
                await q.ExecuteNonQueryAsync(ct);
            }, ct);

            stage = "точный независимый снимок";
            foreach (var (scope, item) in new[] { (A1, first), (A2, freeCourt), (A1, adjacent), (B1, first) })
                await VerifySnapshotAsync(observe, scope, item, ct);
            await using (var q = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM migo_booking.booking)=4
                   AND (SELECT count(*) FROM migo_booking.booking_snapshot)=4
                   AND (SELECT count(*) FROM migo_booking.snapshot_requirement)=6
                   AND (SELECT count(*) FROM migo_booking.allocation)=6
                """, observe))
                Require(await q.ExecuteScalarAsync(ct) is true, "Остались посторонние root/snapshot/requirement/allocation.");
            await using (var clean = new NpgsqlCommand("SELECT NULLIF(current_setting('migo.tenant_id',true),'') IS NULL", loser))
                Require(await clean.ExecuteScalarAsync(ct) is true, "На writer остался транзакционный scope.");

            Console.WriteLine("Booking ledger D3: ordered actual deduped keys (including synthetic collision); real two-writer advisory wait, one COMMIT, one named exclusion; " +
                "shared coach across venues rejects second allocation after court and rolls back whole booking.");
            Console.WriteLine("Booking ledger D3: exact court-only/pair, UTC buffer vs half-open adjacency, A1/A2/B with same IDs, " +
                "deferred incomplete-pair, extra coach and scope/type/range failures, immutable snapshot and no partial rows.");
            return 0;

            async Task InvalidResourceAsync(FixtureScope scope, D3Request request, string[] expectedConstraints)
            {
                await RejectAsync(loser, "23503", expectedConstraints, async tx =>
                {
                    await D3FixtureLedgerWriter.SetScopeAndLockAsync(loser, tx, scope, request, ct);
                    await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(loser, tx, scope, request, ct);
                    await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, scope, request, request.Court, "court", ct);
                    if (request.Coach is { } coach)
                        await D3FixtureLedgerWriter.InsertResourceAsync(loser, tx, scope, request, coach, "coach", ct);
                }, ct);
                Require(await CountAsync(observe, scope, request, ct) == default, "Ошибка FK оставила строки.");
            }
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            var why = error switch
            {
                PostgresException pg => "SQLSTATE " + pg.SqlState,
                ProofFailure proof => proof.Message,
                _ => error.GetType().Name,
            };
            Console.Error.WriteLine($"Booking ledger: {stage}: {why}");
            return 1;
        }
    }

    private static NpgsqlDataSource Source(StandSocket socket, string role, string password) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
        {
            Host = socket.Path, Port = StandSocket.Port, Database = StandSocket.Database, Username = role,
            Password = password, Pooling = false, Enlist = false, SslMode = SslMode.Disable,
            Timeout = 2, CommandTimeout = 4, IncludeErrorDetail = false,
        }.ConnectionString);

    private static async Task VerifyIdentityAsync(NpgsqlConnection c, string run, string role, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT current_database()='migo_stand' AND session_user=@role AND current_user=session_user
               AND current_setting('migo.stand_run',true)=@run
               AND current_setting('server_version_num')::int/10000=18
               AND inet_client_addr() IS NULL AND inet_server_addr() IS NULL AND current_setting('listen_addresses')=''
            """, c);
        q.Parameters.AddWithValue("role", role);
        q.Parameters.AddWithValue("run", run);
        Require(await q.ExecuteScalarAsync(ct) is true, "Нужен свой Stand PostgreSQL 18.");
    }

    private static async Task ObserveWaitAsync(NpgsqlConnection observe, int wait, int hold, Task pending, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q = new NpgsqlCommand("""
            SELECT @hold=ANY(pg_catalog.pg_blocking_pids(@wait))
               AND EXISTS (SELECT FROM pg_catalog.pg_locks WHERE pid=@wait AND locktype='advisory'
                           AND classid=184161053 AND objsubid=2 AND NOT granted)
            """, observe);
        q.Parameters.AddWithValue("hold", hold);
        q.Parameters.AddWithValue("wait", wait);
        while (!pending.IsCompleted)
        {
            if (await q.ExecuteScalarAsync(deadline.Token) is true)
                return;
            await Task.Delay(10, deadline.Token); // Только частота чтения фактического lock graph.
        }
        throw new ProofFailure("Фактическое ожидание PostgreSQL не наблюдалось.");
    }

    private static async Task RejectAsync(NpgsqlConnection c, string code, string[] constraints,
        Func<NpgsqlTransaction, Task> test, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        try
        {
            await test(tx);
        }
        catch (PostgresException error) when (error.SqlState == code &&
            (constraints.Length == 0 || constraints.Contains(error.ConstraintName)))
        {
            return;
        }
        throw new ProofFailure($"Не подтверждён ограниченный SQLSTATE {code}.");
    }

    private static async Task<(long, long, long, long)> CountAsync(NpgsqlConnection c, FixtureScope scope,
        D3Request request, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@booking),
                (SELECT count(*) FROM migo_booking.booking_snapshot WHERE tenant_id=@tenant AND booking_id=@booking),
                (SELECT count(*) FROM migo_booking.snapshot_requirement WHERE tenant_id=@tenant AND booking_id=@booking),
                (SELECT count(*) FROM migo_booking.allocation WHERE tenant_id=@tenant AND booking_id=@booking)
            """, c);
        q.Parameters.AddWithValue("tenant", scope.Tenant);
        q.Parameters.AddWithValue("booking", request.Booking);
        await using var r = await q.ExecuteReaderAsync(ct);
        Require(await r.ReadAsync(ct), "Нет контрольного счётчика.");
        return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));
    }

    private static async Task VerifySnapshotAsync(NpgsqlConnection c, FixtureScope scope, D3Request request, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT b.state,s.id,s.version,s.venue_id,lower(s.game),upper(s.game),s.coach_required,
                   r.id,r.kind,r.buffer_before_seconds,r.buffer_after_seconds,
                   a.id,a.resource_id,lower(a.during),upper(a.during),a.state,
                   lower_inc(a.during) AND NOT upper_inc(a.during)
            FROM migo_booking.booking b
              JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot_id)
              JOIN migo_booking.snapshot_requirement r ON (r.tenant_id,r.booking_id,r.snapshot_id)=(s.tenant_id,s.booking_id,s.id)
              JOIN migo_booking.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id,a.requirement_id)=
                   (r.tenant_id,r.booking_id,r.snapshot_id,r.id)
            WHERE b.tenant_id=@tenant AND b.id=@booking ORDER BY r.kind DESC
            """, c);
        q.Parameters.AddWithValue("tenant", scope.Tenant);
        q.Parameters.AddWithValue("booking", request.Booking);
        await using var rows = await q.ExecuteReaderAsync(ct);
        var resources = new List<(D3Resource Resource, string Kind)> { (request.Court, "court") };
        if (request.Coach is { } coach)
            resources.Add((coach, "coach"));
        foreach (var (resource, kind) in resources)
            Require(await rows.ReadAsync(ct) && rows.GetString(0) == "confirmed" && rows.GetGuid(1) == request.Snapshot &&
                    rows.GetInt64(2) == 1 && rows.GetGuid(3) == scope.Venue && rows.GetFieldValue<DateTimeOffset>(4) == request.Start &&
                    rows.GetFieldValue<DateTimeOffset>(5) == request.End && rows.GetBoolean(6) == (request.Coach is not null) &&
                    rows.GetGuid(7) == resource.Requirement && rows.GetString(8) == kind &&
                    rows.GetInt32(9) == resource.Before && rows.GetInt32(10) == resource.After &&
                    rows.GetGuid(11) == resource.Allocation && rows.GetGuid(12) == resource.Resource &&
                    rows.GetFieldValue<DateTimeOffset>(13) == request.Start.AddSeconds(-resource.Before) &&
                    rows.GetFieldValue<DateTimeOffset>(14) == request.End.AddSeconds(resource.After) &&
                    rows.GetString(15) == "confirmed" && rows.GetBoolean(16),
                "Сохранённый снимок/тип/ресурс или окно не совпали с D3 командой.");
        Require(!await rows.ReadAsync(ct), "Лишнее назначение в snapshot.");
    }

    private static D3Request Request(int id, int hour, Guid court, Guid? coach = null, int courtAfter = 0, int coachBefore = 0) =>
        new(Id(4, id), Id(5, id), Day.AddHours(hour), Day.AddHours(hour+1), Res(id, 1, court, 0, courtAfter),
            coach is { } resource ? Res(id, 2, resource, coachBefore, 0) : null);
    private static D3Resource Res(int id, int slot, Guid resource, int before, int after) =>
        new(resource, Id(6, id*10+slot), Id(7, id*10+slot), before, after);
    private static Guid Id(int family, int id) => Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }
}
