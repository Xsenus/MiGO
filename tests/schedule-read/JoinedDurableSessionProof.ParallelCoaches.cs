using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private sealed record CoachSchedule(VerifiedVenueCalendarContext Context, BookingReadRow[] Rows);

    private static async Task<CoachSchedule> PrepareDenseCoachAsync(NpgsqlConnection control, Guid coach,
        Guid[] archive, CancellationToken ct)
    {
        // Другой аккаунт B1. Занятия сохраняют исходного клиента и назначение тренера 4.
        var context = new VerifiedVenueCalendarContext("fixture-b", new(Id("50000000", 31), new(B, Id("30000000", 11))));
        var start = new DateTimeOffset(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
        await using var tx = await control.BeginTransactionAsync(ct);
        await SetControlScopeAsync(control, tx, ct, B);
        await using var seed = new NpgsqlCommand("""
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id,admitted_at)
            VALUES (@tenant,@account,@admission,statement_timestamp()-interval '2 hours');
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (@tenant,@account,@admission,@session,statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
            INSERT INTO migo_d2_scope.coach_admission(tenant_id,account_id,admission_id,venue_id,coach_id)
            VALUES (@tenant,@account,@admission,@venue,@coach);
            UPDATE migo_c1_read.booking b
            SET starts_at=@start + (f.n-1)*interval '30 minutes', ends_at=@start + f.n*interval '30 minutes'
            FROM unnest(@ids) WITH ORDINALITY AS f(id,n)
            WHERE b.tenant_id=@tenant AND b.venue_id=@venue AND b.id=f.id
            """, control, tx);
        seed.Parameters.AddWithValue("tenant", B);
        seed.Parameters.AddWithValue("account", context.Session.Scope.AccountId);
        seed.Parameters.AddWithValue("admission", Id("70000000", 11));
        seed.Parameters.AddWithValue("session", context.Session.SessionId);
        seed.Parameters.AddWithValue("venue", A1);
        seed.Parameters.AddWithValue("coach", coach);
        seed.Parameters.AddWithValue("start", start);
        seed.Parameters.AddWithValue("ids", archive);
        Require(archive.Length == 257 && await seed.ExecuteNonQueryAsync(ct) == 3 + archive.Length,
            "Не подготовлены допуск и 257 смежных занятий второго тренера B1.");
        await tx.CommitAsync(ct);
        return new(context, archive.Select((id, i) => new BookingReadRow(id,
            new(start.AddMinutes(30 * i), start.AddMinutes(30 * (i + 1))), ReadBookingState.Held)).ToArray());
    }

    private static async Task RevokeCoachAsync(NpgsqlConnection control, NpgsqlTransaction tx, Guid account,
        Guid admission, Guid coach, CancellationToken ct)
    {
        await using var revoke = new NpgsqlCommand("""
            UPDATE migo_d2_scope.coach_admission SET revoked_at=clock_timestamp()
            WHERE tenant_id=@tenant AND account_id=@account AND admission_id=@admission
                AND venue_id=@venue AND coach_id=@coach AND revoked_at IS NULL
            """, control, tx);
        revoke.Parameters.AddWithValue("tenant", B);
        revoke.Parameters.AddWithValue("account", account);
        revoke.Parameters.AddWithValue("admission", admission);
        revoke.Parameters.AddWithValue("venue", A1);
        revoke.Parameters.AddWithValue("coach", coach);
        Require(await revoke.ExecuteNonQueryAsync(ct) == 1, "Не подтверждён отзыв допуска тренера B1.");
    }

    private static async Task CheckParallelCoachesAsync(NpgsqlDataSource resolver, NpgsqlDataSource[] sources,
        string run, NpgsqlConnection observe, NpgsqlConnection block, CoachSchedule a, CoachSchedule b,
        CoachSchedule dense, CancellationToken ct)
    {
        // У каждого пула один физический backend без сброса. Меняем контексты по кругу между раундами.
        var readers = sources.Select(s => new PostgresVenueBookingRead(resolver, s, VenueSessionAuthority.Durable)).ToArray();
        var pids = await CleanReadersAsync();
        Require(pids.Distinct().Count() == 3, "Нужны три разных подключения тренеров.");
        var window = new ScheduleWindow(dense.Rows[0].Window.Start, dense.Rows[^1].Window.Start);
        var overflow = window with { End = window.End.AddMicroseconds(1) };
        const int size = ScopedBookingReader.MaxPage;
        var first = await RoundAsync(readers[0], readers[1], readers[2], window, null, revoke: false);
        var cursor = first.Response.Next ?? throw new ProofFailure("Нет продолжения при 256 занятиях.");
        Require(Rejected(await readers[0].ReadCoachListObservedAsync(b.Context, A1, window, size, null, cursor, ct)) &&
                Rejected(await readers[1].ReadCoachListObservedAsync(a.Context, A1, window, size, null, cursor, ct)),
            "Курсор второго тренера открыл страницу другому профилю или клубу.");

        var expected = dense.Rows[..^1];
        var page = first.Response;
        for (var offset = 0; offset < expected.Length; offset += size)
        {
            if (offset > 0)
                page = await readers[0].ReadCoachWindowAsync(dense.Context, A1, window, size, null, page.Next, ct);
            Require(page is { Status: ScopedReadStatus.Found, Rows: { } rows } &&
                    rows.SequenceEqual(expected.Skip(offset).Take(size)) &&
                    (page.Next is not null) == (offset + size < expected.Length),
                "Нужны все 256 занятий второго тренера B1 по порядку без пропусков и повторов.");
        }
        Require(first.Phase == PostgresReadPhase.FinalMatched &&
                await readers[1].ReadCoachWindowAsync(dense.Context, A1, window, size, ReadBookingState.Confirmed, null, ct)
                    is { Status: ScopedReadStatus.Found, Rows.Count: 0, Next: null } &&
                Rejected(await readers[2].ReadCoachListObservedAsync(dense.Context, A1, overflow, size, null, null, ct)),
            "Фильтр допустим при 256 занятиях. При 257 занятиях выдача закрыта.");

        var over = await RoundAsync(readers[1], readers[2], readers[0], overflow, ReadBookingState.Confirmed, revoke: false);
        Require(Rejected(over), "Фильтр статуса не должен скрывать переполнение периода.");
        var revoked = await RoundAsync(readers[2], readers[0], readers[1], window, null, revoke: true);
        Require(revoked.Phase == PostgresReadPhase.FinalMissing && Denied(revoked.Response) &&
                Rejected(await readers[0].ReadCoachListObservedAsync(dense.Context, A1, window, size, null, cursor, ct)),
            "Отзыв допуска второго тренера должен закрыть выдачу и продолжение.");
        Require((await CleanReadersAsync()).SequenceEqual(pids), "Подмена подключения после отзыва допуска.");

        Task<int[]> CleanReadersAsync() =>
            Task.WhenAll(sources.Select(s => CleanAsync(s, run, "migo_d2_coach_reader", ct)));

        // Ошибка хранилища тоже закрывает выдачу, но не подтверждает ожидаемый отказ.
        static bool Rejected(ObservedBookingRead<VenueCalendarList> result) =>
            result.Phase == PostgresReadPhase.NoFinalCheck && Denied(result.Response);

        async Task<ObservedBookingRead<VenueCalendarList>> RoundAsync(PostgresVenueBookingRead readA,
            PostgresVenueBookingRead readB, PostgresVenueBookingRead readDense, ScheduleWindow period,
            ReadBookingState? filter, bool revoke)
        {
            Task<ObservedBookingRead<VenueCalendarList>[]>? all = null;
            try
            {
                await using var tx = await block.BeginTransactionAsync(ct);
                await SetControlScopeAsync(block, tx, ct, B);
                await using var table = new NpgsqlCommand("LOCK TABLE migo_c1_read.booking IN ACCESS EXCLUSIVE MODE", block, tx);
                await table.ExecuteNonQueryAsync(ct);
                var pending = new[]
                {
                    readA.ReadCoachListObservedAsync(a.Context, A1, period, size, null, null, ct).AsTask(),
                    readB.ReadCoachListObservedAsync(b.Context, A1, period, size, null, null, ct).AsTask(),
                    readDense.ReadCoachListObservedAsync(dense.Context, A1, period, size, filter, null, ct).AsTask()
                };
                all = Task.WhenAll(pending);
                await ObserveCoachWaitsAsync(observe, pids, block.ProcessID, pending, ct);
                if (revoke)
                    await RevokeCoachAsync(block, tx, dense.Context.Session.Scope.AccountId, Id("70000000", 11),
                        Id("30000000", 4), ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                // Транзакция с блокировкой уже закрыта. Дожидаемся читателей до удаления фикстуры.
                if (all is not null)
                    await all;
                throw;
            }
            var results = await all;
            Require(Matches(results[0], a) && Matches(results[1], b),
                "Параллельное чтение изменило расписание первого тренера A1 или B1.");
            Require((await CleanReadersAsync()).SequenceEqual(pids),
                "После параллельного чтения изменились физические подключения.");
            return results[2];
        }

        static bool Matches(ObservedBookingRead<VenueCalendarList> result, CoachSchedule schedule) =>
            result is { Phase: PostgresReadPhase.FinalMatched, Response: { Status: ScopedReadStatus.Found,
                Rows: { } rows, Next: null } } && rows.SequenceEqual(schedule.Rows);
    }

    private static async Task ObserveCoachWaitsAsync(NpgsqlConnection observe, int[] pids, int blocker,
        Task[] pending, CancellationToken ct)
    {
        // Один снимок графа блокировок. Последовательные чтения не могут дать три разных ожидающих PID.
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q = new NpgsqlCommand("""
            SELECT count(DISTINCT pid)=3 FROM pg_catalog.pg_locks
            WHERE pid=ANY(@pids) AND locktype='relation' AND mode='AccessShareLock' AND NOT granted
              AND relation='migo_c1_read.booking'::regclass AND @blocker=ANY(pg_catalog.pg_blocking_pids(pid))
            """, observe);
        q.Parameters.AddWithValue("pids", pids);
        q.Parameters.AddWithValue("blocker", blocker);
        while (pending.All(t => !t.IsCompleted))
        {
            if (await q.ExecuteScalarAsync(watch.Token) is true)
                return;
            await Task.Delay(12, watch.Token);
        }
        throw new ProofFailure("Не подтверждено одновременное ожидание трёх тренеров на таблице броней.");
    }
}
