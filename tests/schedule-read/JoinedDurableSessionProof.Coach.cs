using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static async Task CheckCoachAsync(NpgsqlDataSource resolver, NpgsqlDataSource source,
        PostgresVenueBookingRead admin, PostgresVenueBookingRead client, PostgresVenueBookingMove move,
        NpgsqlConnection observe, NpgsqlConnection block, int coachPid, CancellationToken ct)
    {
        var read = new PostgresVenueBookingRead(resolver, source, VenueSessionAuthority.Durable);
        var account = Id("30000000", 10);
        var coach = Id("30000000", 3);
        var other = Id("30000000", 4);
        var a = new VerifiedVenueCalendarContext("fixture-a", new(Id("50000000", 20), new(A, account)));
        var b = new VerifiedVenueCalendarContext("fixture-b", new(Id("50000000", 30), new(B, account)));
        var id = Id("40000000", 1);
        var start = new DateTimeOffset(2030, 1, 2, 10, 0, 0, TimeSpan.Zero);
        var inA = new BookingReadRow(id, new(start, start.AddHours(1)), ReadBookingState.Confirmed);
        var inB = inA with { Window = new(start.AddHours(4), start.AddHours(5)) };
        var unavailable = new BookingObjectRead(ScopedReadStatus.Unavailable);
        await CheckRlsAsync(a, [id]);
        Require(await read.ReadCoachAsync(a, A1, id, ct) == new BookingObjectRead(ScopedReadStatus.Found, inA) &&
                await read.ReadCoachAsync(b, A1, id, ct) == new BookingObjectRead(ScopedReadStatus.Found, inB),
            "Тренер должен получить разные занятия A1 и B1 с одинаковым локальным ID.");
        Require(await read.ReadCoachAsync(a, A2, id, ct) == unavailable &&
                Denied(await read.ReadCoachListAsync(a, A2, 1, null, null, ct)) &&
                await read.ReadCoachAsync(a, A1, Booking, ct) == unavailable &&
                await read.ReadCoachAsync(Scope(A, a.Session.SessionId), A1, id, ct) == unavailable &&
                await read.ReadCoachAsync(a with { Session = new(b.Session.SessionId, a.Session.Scope) }, A1, id, ct) == unavailable &&
                await read.ReadCoachAsync(b with { RegisteredPublicId = "fixture-a" }, A1, id, ct) == unavailable,
            "Нужны назначение на занятие, допуск на площадку и сессия тренера в том же клубе.");
        Require(await admin.ReadAsync(a, A1, id, ct) == unavailable &&
                Denied(await admin.ReadListAsync(a, A1, 1, null, null, ct)) &&
                await client.ReadOwnAsync(a, A1, id, ct) == unavailable &&
                await move.MoveObservedAsync(a, new(A1, id, Item2, 1, "d2-coach"), ct) is
                    { Result.Status: VenueBookingMoveStatus.Unavailable, Result.Receipt: null, Phase: VenueBookingMovePhase.FirstAccessDenied },
            "Допуск тренера не даёт чтения от имени клиента, прав администратора или переноса.");

        // В B1 по занятию в день. Только последнее назначено тренеру 3, у всех client_id совпадает с ID аккаунта.
        var ids = Enumerable.Range(1, 1025).Select(i => Id("45000000", i)).ToArray();
        var extra = new BookingReadRow(ids[^1], new(inB.Window.End, inB.Window.End.AddHours(1)), ReadBookingState.Held);
        await ChangeBookingsAsync(remove: false);
        try
        {
            await CheckRlsAsync(b, [id, extra.Id]);
            await CheckCoachPlansAsync(block, source, b, withArchive: false, ct);
            var first = await read.ReadCoachListAsync(b, A1, 1, null, null, ct);
            var cursor = first.Next ?? throw new ProofFailure("Нет продолжения расписания тренера B1.");
            var second = await read.ReadCoachListAsync(b, A1, 1, null, cursor, ct);
            Require(cursor.Position.View == BookingReadView.CoachOwn &&
                    first is { Status: ScopedReadStatus.Found, Rows: [var left] } && left == inB &&
                    second is { Status: ScopedReadStatus.Found, Rows: [var right], Next: null } && right == extra &&
                    Denied(await read.ReadCoachListAsync(a, A1, 1, null, cursor, ct)) &&
                    await client.ReadOwnAsync(b, A1, extra.Id, ct) == unavailable,
                "Чужие занятия должны исключаться до лимита. Совпадение ID не даёт клиентского допуска.");
            var window = new ScheduleWindow(inB.Window.Start.AddMinutes(30), extra.Window.End.AddMinutes(-30));
            Require(await read.ReadCoachWindowAsync(b, A1, window, 1, ReadBookingState.Held, null, ct) is
                        { Status: ScopedReadStatus.Found, Rows: [var row], Next: null } && row == extra &&
                    await read.ReadCoachWindowAsync(b, A1, inB.Window, 1, ReadBookingState.Held, null, ct) is
                        { Status: ScopedReadStatus.Found, Rows.Count: 0, Next: null },
                "Фильтр периода должен вернуть занятие целиком и исключить соседнее за правой границей.");

            await ReassignAsync([extra.Id], coach, other);
            Require(Denied(await read.ReadCoachListAsync(b, A1, 1, null, cursor, ct)) &&
                    await read.ReadCoachAsync(b, A1, extra.Id, ct) == unavailable,
                "Смена тренера должна закрыть карточку и старое продолжение.");
            await CheckRlsAsync(b, [id]);
            await ReassignAsync([extra.Id], other, coach);
            Require(await read.ReadCoachAsync(b, A1, extra.Id, ct) == new BookingObjectRead(ScopedReadStatus.Found, extra) &&
                    Denied(await read.ReadCoachListAsync(b, A1, 1, null, cursor, ct)),
                "Возврат занятия тренеру не восстанавливает прежнюю версию расписания.");

            // Ограничение в 256 применяется после отбора по времени. Более старые назначения не вытесняют текущие.
            var archive = ids[..ScopedBookingReader.ListTake];
            await ReassignAsync(archive, other, coach);
            await CheckCoachPlansAsync(block, source, b, withArchive: true, ct);
            var current = await read.ReadCoachWindowAsync(b, A1, window, 1, null, null, ct);
            Require(Denied(await read.ReadCoachListAsync(b, A1, 1, null, null, ct)) &&
                    current is { Status: ScopedReadStatus.Found, Rows: [var head], Next: { } next } && head == inB &&
                    await read.ReadCoachWindowAsync(b, A1, window, 1, null, next, ct) is
                        { Status: ScopedReadStatus.Found, Rows: [var tail], Next: null } && tail == extra &&
                    await read.ReadCoachWindowAsync(b, A1, extra.Window, 2, null, null, ct) is
                        { Status: ScopedReadStatus.Found, Rows: [var adjacent], Next: null } && adjacent == extra,
                "История тренера не должна нарушать пагинацию и границы текущего периода.");
            await ReassignAsync(archive, coach, other);

            await using var tx = await block.BeginTransactionAsync(ct);
            await SetControlScopeAsync(block, tx, ct, B);
            await using var table = new NpgsqlCommand("LOCK TABLE migo_c1_read.booking IN ACCESS EXCLUSIVE MODE", block, tx);
            await table.ExecuteNonQueryAsync(ct);
            var pending = read.ReadCoachListObservedAsync(b, A1, null, 1, null, null, ct).AsTask();
            await ObserveWaitAsync(observe, coachPid, block.ProcessID, advisory: false, pending, ct);
            await using var revoke = new NpgsqlCommand("""
                UPDATE migo_d2_scope.coach_admission SET revoked_at=clock_timestamp()
                WHERE tenant_id=@tenant AND account_id=@account AND admission_id=@admission
                    AND venue_id=@venue AND coach_id=@coach AND revoked_at IS NULL
                """, block, tx);
            revoke.Parameters.AddWithValue("tenant", B);
            revoke.Parameters.AddWithValue("account", account);
            revoke.Parameters.AddWithValue("admission", Id("70000000", 10));
            revoke.Parameters.AddWithValue("venue", A1);
            revoke.Parameters.AddWithValue("coach", coach);
            Require(await revoke.ExecuteNonQueryAsync(ct) == 1, "Не подтверждён отзыв допуска тренера B1.");
            await tx.CommitAsync(ct);
            var denied = await pending;
            Require(denied.Phase == PostgresReadPhase.FinalMissing && Denied(denied.Response) &&
                    await read.ReadCoachAsync(b, A1, id, ct) == unavailable &&
                    await read.ReadCoachAsync(a, A1, id, ct) == new BookingObjectRead(ScopedReadStatus.Found, inA),
                "Отзыв между проверками должен закрыть расписание B1 и сохранить доступ в A1.");
            await CheckRlsAsync(b, []);
        }
        finally
        {
            await ChangeBookingsAsync(remove: true);
        }

        async Task CheckRlsAsync(VerifiedVenueCalendarContext context, Guid[] expected)
        {
            await using var c = await source.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            Require(await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, context.Session.Scope,
                VenueSessionAuthority.Durable, ct), "Не задан контекст тренера.");
            await using var count = new NpgsqlCommand("SELECT count(id) FROM migo_c1_read.booking", c, tx);
            Require(await count.ExecuteScalarAsync(ct) is 0L, "Брони видны тренеру без сессии.");
            await using var bind = new NpgsqlCommand("SELECT set_config('migo.d2_session_id', @session, true)", c, tx);
            var session = bind.Parameters.AddWithValue("session", (context == a ? b : a).Session.SessionId.ToString("D"));
            await bind.ExecuteScalarAsync(ct);
            Require(await count.ExecuteScalarAsync(ct) is 0L, "Сессия другого клуба открыла расписание.");
            session.Value = context.Session.SessionId.ToString("D");
            await bind.ExecuteScalarAsync(ct);
            // FULL JOIN без WHERE выявит и лишнюю бронь, и назначение без доступной карточки.
            await using var q = new NpgsqlCommand("""
                SELECT b.tenant_id,b.venue_id,b.id,c.coach_id FROM migo_c1_read.booking b
                FULL JOIN migo_d2_scope.booking_coach c USING (tenant_id,venue_id,id) ORDER BY b.id
                """, c, tx);
            await using (var rows = await q.ExecuteReaderAsync(ct))
            {
                foreach (var booking in expected)
                    Require(await rows.ReadAsync(ct) && !rows.IsDBNull(0) && !rows.IsDBNull(3) &&
                            rows.GetGuid(0) == context.Session.Scope.TenantId &&
                            rows.GetGuid(1) == A1 && rows.GetGuid(2) == booking && rows.GetGuid(3) == coach,
                        "RLS тренера вернула неверное занятие.");
                Require(!await rows.ReadAsync(ct), "RLS тренера открыла лишние брони.");
            }
            if (context == a)
            {
                // Даже для доступного занятия столбец клиента закрыт. После ошибки тот же backend обслужит A и B.
                await using var denied = new NpgsqlCommand("SELECT client_id FROM migo_c1_read.booking LIMIT 1", c, tx);
                try
                {
                    await denied.ExecuteScalarAsync(ct);
                    throw new ProofFailure("Тренеру доступен идентификатор клиента.");
                }
                catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
                {
                    await tx.RollbackAsync(ct);
                }
            }
        }

        async Task ReassignAsync(Guid[] bookings, Guid previous, Guid next)
        {
            await using var tx = await block.BeginTransactionAsync(ct);
            await SetControlScopeAsync(block, tx, ct, B);
            await using var q = new NpgsqlCommand("""
                UPDATE migo_d2_scope.booking_coach SET coach_id=@next
                WHERE tenant_id=@tenant AND venue_id=@venue AND id=ANY(@ids) AND coach_id=@previous
                """, block, tx);
            q.Parameters.AddWithValue("tenant", B);
            q.Parameters.AddWithValue("venue", A1);
            q.Parameters.AddWithValue("ids", bookings);
            q.Parameters.AddWithValue("previous", previous);
            q.Parameters.AddWithValue("next", next);
            Require(await q.ExecuteNonQueryAsync(ct) == bookings.Length, "Не подтверждена смена тренера B1.");
            await tx.CommitAsync(ct);
        }

        async Task ChangeBookingsAsync(bool remove)
        {
            await using var tx = await block.BeginTransactionAsync(ct);
            await SetControlScopeAsync(block, tx, ct, B);
            await using var q = new NpgsqlCommand(remove ? """
                DELETE FROM migo_c1_read.booking
                WHERE tenant_id=@tenant AND venue_id=@venue AND client_id=@account AND id=ANY(@ids)
                """ : """
                INSERT INTO migo_c1_read.booking(tenant_id,venue_id,id,client_id,starts_at,ends_at,state)
                SELECT @tenant,@venue,id,@account,@start + n * interval '24 hours',@end + n * interval '24 hours',1
                FROM unnest(@ids) WITH ORDINALITY AS fixture(id,n)
                """, block, tx);
            q.Parameters.AddWithValue("tenant", B);
            q.Parameters.AddWithValue("venue", A1);
            q.Parameters.AddWithValue("account", account);
            q.Parameters.AddWithValue("ids", ids);
            if (!remove)
            {
                q.Parameters.AddWithValue("start", extra.Window.Start.AddDays(-ids.Length));
                q.Parameters.AddWithValue("end", extra.Window.End.AddDays(-ids.Length));
            }
            Require(await q.ExecuteNonQueryAsync(ct) == ids.Length, "Не совпало число тестовых занятий B1.");
            if (!remove)
            {
                q.CommandText = """
                    INSERT INTO migo_d2_scope.booking_coach(tenant_id,venue_id,id,coach_id)
                    SELECT @tenant,@venue,id,CASE WHEN id=@extra THEN @coach ELSE @other END
                    FROM unnest(@ids) AS fixture(id)
                    """;
                q.Parameters.AddWithValue("extra", extra.Id);
                q.Parameters.AddWithValue("coach", coach);
                q.Parameters.AddWithValue("other", other);
                Require(await q.ExecuteNonQueryAsync(ct) == ids.Length, "Не совпало число назначений тренера B1.");
            }
            await tx.CommitAsync(ct);
        }
    }
}
