using System.Runtime.ExceptionServices;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal sealed class ProofFailure(string message) : InvalidOperationException(message);

internal sealed class BookingRaceProof(NpgsqlDataSource source, string run)
{
    private const int Requests = 100;
    private static readonly Guid ClubA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid ClubB = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid SiteA1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid SiteA2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid CourtA1 = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid CourtA2 = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid Coach = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid CoachBOnly = Guid.Parse("30000000-0000-0000-0000-000000000004");
    private static readonly DateTimeOffset Start = new(2027, 1, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddHours(1);

    internal async Task RunAsync(CancellationToken ct)
    {
        await using var observer = await source.OpenConnectionAsync(ct);
        await CheckBackendAsync(observer, ct);
        await using var empty = new NpgsqlCommand("""
            SELECT to_regnamespace('booking_race') IS NULL AND
                   NOT EXISTS (SELECT 1 FROM pg_extension WHERE extname='btree_gist')
            """, observer);
        Require(await empty.ExecuteScalarAsync(ct) is true, "Перед стартом ожидается чистая схема и отсутствие btree_gist.");

        try
        {
            using var fixture = new StreamReader(typeof(BookingRaceProof).Assembly
                .GetManifestResourceStream("MiGO.Booking.RaceFixture.sql") ??
                throw new ProofFailure("Нет встроенной SQL-фикстуры."));
            await using var create = new NpgsqlCommand(await fixture.ReadToEndAsync(ct), observer);
            await create.ExecuteNonQueryAsync(ct);
            await using var inaccessible = new NpgsqlCommand("""
                SELECT NOT has_schema_privilege('migo_api','booking_race','USAGE,CREATE')
                    AND NOT has_table_privilege('migo_api','booking_race.booking','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege('migo_api','booking_race.snapshot','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege('migo_api','booking_race.allocation','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege('migo_api','booking_race.fixture_payment_outcome','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege('migo_api','booking_race.fixture_command_claim','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_table_privilege('migo_api','booking_race.fixture_command_receipt','SELECT,INSERT,UPDATE,DELETE')
                    AND NOT has_sequence_privilege('migo_api','booking_race.fixture_command_booking_id','USAGE,SELECT,UPDATE')
                """, observer);
            Require(await inaccessible.ExecuteScalarAsync(ct) is true, "Учебная книга не должна быть доступна migo_api.");

            var a = new FixtureScope(ClubA, SiteA1);
            var b = new FixtureScope(ClubB, SiteA1); // Те же локальные ID площадки и ресурсов.
            var otherSite = new FixtureScope(ClubA, SiteA2);
            var winner = await RaceAsync(observer, a, ct);
            var won = new PairRequest(winner, CourtA1, Coach, Start, End);
            await VerifyRowsAsync(observer, [(a, won)], ct);

            // На втором корте первый INSERT проходит, второй получает 23P01 по общему тренеру.
            var laterLoss = new PairRequest(101, CourtA2, Coach, Start, End);
            var busy = await FixtureBookingWriter.ConfirmAsync(observer, otherSite, laterLoss, ct);
            Require(busy is { Status: PairStatus.Busy, InsertedCourt: true },
                "Не доказан rollback после первого INSERT на другой площадке.");

            await ExpectForeignKeyAsync(async () =>
                _ = await FixtureBookingWriter.ConfirmAsync(observer, otherSite, won with { Id = 102 }, ct),
                "race_court_placement");

            var foreign = await FixtureBookingWriter.ConfirmAsync(observer, a, won with { Id = 103, Coach = CoachBOnly }, ct);
            Require(foreign is { Status: PairStatus.OutsideFixture, InsertedCourt: false },
                "Ресурс только клуба B оказался доступен A.");

            var adjacent = won with { Id = 104, Start = End, End = End.AddHours(1) };
            await RequireConfirmedAsync(observer, a, adjacent, ct);
            await RequireConfirmedAsync(observer, b, won, ct); // Совпадает даже локальный ID брони.

            await using (var tx = await observer.BeginTransactionAsync(ct))
            {
                var incomplete = won with { Id = 105, Start = End.AddHours(1), End = End.AddHours(2) };
                await FixtureBookingWriter.InsertSnapshotAsync(observer, tx, a, incomplete, ct);
                await FixtureBookingWriter.InsertAllocationAsync(observer, tx, a, incomplete, "court", incomplete.Court, ct);
                await ExpectForeignKeyAsync(async () => await tx.CommitAsync(ct), "race_complete_coach", "race_current_coach_state");
            }

            await VerifyRowsAsync(observer, [(a, won), (a, adjacent), (b, won)], ct);
            await new FixtureHoldProof(source, CheckBackendAsync).RunAsync(observer, ct);
            await new FixtureMoveProof(source, CheckBackendAsync).RunAsync(observer, ct);
            await new FixtureIdempotencyProof(source, CheckBackendAsync).RunAsync(observer, ct);
        }
        finally
        {
            // Даже при падении пробы завершаем очистку отдельно от общего дедлайна.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await using var drop = new NpgsqlCommand("""
                DROP SCHEMA IF EXISTS booking_race CASCADE;
                DROP EXTENSION IF EXISTS btree_gist;
                """, observer);
            await drop.ExecuteNonQueryAsync(cleanup.Token);
            Require(await empty.ExecuteScalarAsync(cleanup.Token) is true, "Схема или btree_gist остались после пробы.");
        }

        Console.WriteLine("Booking race: 100 distinct PG18 backends, 99 concurrent waiters, one COMMIT and 99 named 23P01; exact pairs, cross-site second-allocation rollback, adjacent and B independent; fixture schema removed.");
    }

    private async Task<int> RaceAsync(NpgsqlConnection observer, FixtureScope scope, CancellationToken ct)
    {
        // Каждый task сам владеет своим небассейновым соединением; барьер открывается только после 100 backend.
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var opened = new int[Requests];
        var readyCount = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var winnerPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task AwaitPhaseAsync(Task phase)
        {
            var completed = await Task.WhenAny(phase, failed.Task).WaitAsync(round.Token);
            if (completed == failed.Task)
                ExceptionDispatchInfo.Capture(await failed.Task).Throw();
            await phase;
        }

        async Task<PairOutcome> AttemptAsync(int entry)
        {
            try
            {
                await using var connection = await source.OpenConnectionAsync(round.Token);
                await CheckBackendAsync(connection, round.Token);
                opened[entry - 1] = connection.ProcessID;
                if (Interlocked.Increment(ref readyCount) == Requests)
                    ready.SetResult();

                await start.Task.WaitAsync(round.Token);
                var request = new PairRequest(entry, CourtA1, Coach, Start, End);
                return await FixtureBookingWriter.ConfirmAsync(connection, scope, request, round.Token, async () =>
                {
                    Require(winnerPid.TrySetResult(connection.ProcessID), "Больше одного незакоммиченного победителя.");
                    await commit.Task.WaitAsync(round.Token);
                });
            }
            catch (Exception error)
            {
                failed.TrySetResult(error);
                throw;
            }
        }

        var attempts = Task.WhenAll(Enumerable.Range(1, Requests).Select(AttemptAsync));
        try
        {
            await AwaitPhaseAsync(ready.Task);
            Require(opened.All(pid => pid > 0 && pid != observer.ProcessID) && opened.Distinct().Count() == Requests,
                "Не получены 100 независимых серверных backend.");
            start.SetResult();
            await AwaitPhaseAsync(winnerPid.Task);
            var elected = await winnerPid.Task;
            await ObserveWaitersAsync(observer, opened.Where(pid => pid != elected).ToArray(), round.Token);
            commit.SetResult();

            var outcomes = await attempts;
            Require(outcomes.Select(x => x.Id).Order().SequenceEqual(Enumerable.Range(1, Requests)) &&
                    outcomes.Count(x => x.Status == PairStatus.Confirmed) == 1 &&
                    outcomes.Count(x => x is { Status: PairStatus.Busy, InsertedCourt: false }) == Requests - 1,
                "Нужны один подтверждённый COMMIT и 99 конфликтов корта по EXCLUDE.");
            return outcomes.Single(x => x.Status == PairStatus.Confirmed).Id;
        }
        finally
        {
            await round.CancelAsync();
            // Дожидаемся закрытия всех соединений и отката перед удалением общей фикстуры.
            try
            {
                await attempts;
            }
            catch (Exception)
            {
                // Основной путь уже получает ошибку фазы/заявки; очистка её не подменяет.
            }
        }
    }

    private static async Task ObserveWaitersAsync(NpgsqlConnection observer, int[] pids, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity
            WHERE pid=ANY(@pids) AND datname=current_database()
              AND state='active' AND wait_event_type='Lock'
              AND position('booking-race-resource-lock' IN query)>0
            """, observer);
        command.Parameters.AddWithValue("pids", pids);
        // Победитель ждёт только в фикстуре, чтобы наблюдение доказывало гонку, а не быстрый последовательный цикл.
        using var sample = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sample.CancelAfter(TimeSpan.FromSeconds(8));
        Require(pids.Length == Requests - 1, "Для наблюдения ожидаются ровно 99 разных PID.");
        while (true)
        {
            if (await command.ExecuteScalarAsync(sample.Token) is not long count)
                throw new ProofFailure("Наблюдатель не получил число конкурентных ожиданий.");
            if (count == pids.Length)
                return;
            await Task.Delay(25, sample.Token);
        }
    }

    private async Task CheckBackendAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand("""
            SELECT current_database()='migo_stand'
                   AND current_user='migo_bootstrap' AND session_user='migo_bootstrap'
                   AND current_setting('migo.stand_run', true)=@run AND current_setting('listen_addresses')=''
                   AND current_setting('server_version_num')::integer BETWEEN 180000 AND 189999
                   AND inet_client_addr() IS NULL AND inet_server_addr() IS NULL
            """, connection);
        check.Parameters.AddWithValue("run", run);
        Require(await check.ExecuteScalarAsync(ct) is true, "Отклонено соединение без идентичности одноразового PG18.");
    }

    private static async Task ExpectForeignKeyAsync(Func<Task> action, params string[] constraints)
    {
        try
        {
            await action();
        }
        catch (PostgresException error) when (
            error.SqlState == PostgresErrorCodes.ForeignKeyViolation && constraints.Contains(error.ConstraintName))
        {
            return;
        }
        throw new ProofFailure("Не получен ожидаемый 23503 ограничения фикстуры.");
    }

    private static async Task RequireConfirmedAsync(
        NpgsqlConnection connection, FixtureScope scope, PairRequest request, CancellationToken ct)
    {
        Require(await FixtureBookingWriter.ConfirmAsync(connection, scope, request, ct) is
            { Status: PairStatus.Confirmed, InsertedCourt: true }, "Контрольное назначение должно подтвердиться.");
    }

    private static async Task VerifyRowsAsync(
        NpgsqlConnection connection, (FixtureScope Scope, PairRequest Request)[] expected, CancellationToken ct)
    {
        var expectedRoots = expected.Select(x => (x.Scope.Tenant, x.Request.Id, 1)).ToHashSet();
        await using (var check = new NpgsqlCommand("SELECT tenant_id,id,current_snapshot FROM booking_race.booking", connection))
        await using (var rows = await check.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
                Require(expectedRoots.Remove((rows.GetGuid(0), rows.GetInt32(1), rows.GetInt32(2))), "Лишняя бронь или неверный снимок.");
            Require(expectedRoots.Count == 0, "Не хватает корневой записи.");
        }

        var expectedSnapshots = expected.Select(x => (x.Scope.Tenant, x.Request.Id, 1, x.Scope.Venue,
            x.Request.Court, x.Request.Coach, x.Request.Start, x.Request.End)).ToHashSet();
        await using (var check = new NpgsqlCommand("""
            SELECT tenant_id, booking_id, id, venue_id, court_id, coach_id, lower(during), upper(during)
            FROM booking_race.snapshot
            """, connection))
        await using (var rows = await check.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
                Require(expectedSnapshots.Remove((rows.GetGuid(0), rows.GetInt32(1), rows.GetInt32(2), rows.GetGuid(3),
                    rows.GetGuid(4), rows.GetGuid(5), rows.GetFieldValue<DateTimeOffset>(6), rows.GetFieldValue<DateTimeOffset>(7))),
                    "Лишний или изменённый снимок.");
            Require(expectedSnapshots.Count == 0, "Не хватает точного снимка.");
        }

        var expectedAllocations = expected.SelectMany(x => new[]
        {
            (x.Scope.Tenant, x.Request.Id, 1, x.Scope.Venue, x.Request.Court, "court", x.Request.Start, x.Request.End),
            (x.Scope.Tenant, x.Request.Id, 1, x.Scope.Venue, x.Request.Coach, "coach", x.Request.Start, x.Request.End)
        }).ToHashSet();
        await using (var check = new NpgsqlCommand("""
            SELECT tenant_id, booking_id, snapshot_id, venue_id, resource_id, kind, lower(during), upper(during)
            FROM booking_race.allocation
            """, connection))
        await using (var rows = await check.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
                Require(expectedAllocations.Remove((rows.GetGuid(0), rows.GetInt32(1), rows.GetInt32(2),
                    rows.GetGuid(3), rows.GetGuid(4), rows.GetString(5), rows.GetFieldValue<DateTimeOffset>(6), rows.GetFieldValue<DateTimeOffset>(7))),
                    "Лишнее или неверное назначение ресурса.");
            Require(expectedAllocations.Count == 0, "Пара ресурсов не полностью подтверждена.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }
}
