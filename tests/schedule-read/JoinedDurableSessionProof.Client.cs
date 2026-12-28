using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static async Task CheckClientRlsAsync(NpgsqlDataSource source, bool revoked, CancellationToken ct)
    {
        // Заведомо без прикладных WHERE: PostgreSQL сам должен исключить чужой профиль, A2 и B.
        await using var c = await source.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, new(A, Id("30000000", 9)),
            VenueSessionAuthority.Durable, ct), "Не задан клиентский контекст A.");
        await using var count = new NpgsqlCommand("SELECT count(id) FROM migo_c1_read.booking", c, tx);
        Require(await count.ExecuteScalarAsync(ct) is 0L, "Без сессии клиентская роль видит брони.");
        await using var bind = new NpgsqlCommand("SELECT set_config('migo.d2_session_id', @session, true)", c, tx);
        var session = bind.Parameters.AddWithValue("session", Id("50000000", 29).ToString("D"));
        await bind.ExecuteScalarAsync(ct);
        Require(await count.ExecuteScalarAsync(ct) is 0L, "Сессия B открыла брони A.");
        session.Value = Id("50000000", 19).ToString("D");
        await bind.ExecuteScalarAsync(ct);
        await using var visible = new NpgsqlCommand("""
            SELECT count(*)=1 AND bool_and((tenant_id,venue_id,id,client_id)=(@tenant,@venue,@id,@client))
            FROM migo_c1_read.booking
            """, c, tx);
        visible.Parameters.AddWithValue("tenant", A);
        visible.Parameters.AddWithValue("venue", A1);
        visible.Parameters.AddWithValue("id", Booking);
        visible.Parameters.AddWithValue("client", Account);
        if (revoked)
            Require(await count.ExecuteScalarAsync(ct) is 0L, "Клиентская RLS открыла брони после отзыва связи A1.");
        else
            Require(await visible.ExecuteScalarAsync(ct) is true, "Клиентская RLS должна открыть ровно свою строку A1.");
        await tx.CommitAsync(ct);
    }

    private static async Task CheckClientAsync(NpgsqlDataSource resolver, NpgsqlDataSource source, PostgresVenueBookingRead admin,
        PostgresVenueBookingMove move, NpgsqlConnection observe, NpgsqlConnection block, int clientPid, CancellationToken ct)
    {
        // Аккаунт 9 связан с профилем 6. Аккаунт администратора 6 такой связи не имеет.
        var client = new PostgresVenueBookingRead(resolver, source, VenueSessionAuthority.Durable);
        await CheckClientRlsAsync(source, revoked: false, ct);
        var account = Id("30000000", 9);
        var a = new VerifiedVenueCalendarContext("fixture-a", new(Id("50000000", 19), new(A, account)));
        var b = new VerifiedVenueCalendarContext("fixture-b", new(Id("50000000", 29), new(B, account)));
        var start = new DateTimeOffset(2030, 1, 2, 10, 0, 0, TimeSpan.Zero);
        var own = new BookingReadRow(Booking, new(start, start.AddHours(1)), ReadBookingState.Confirmed);
        var otherClub = own with { Window = new(start.AddHours(4), start.AddHours(5)) };
        var unavailable = new BookingObjectRead(ScopedReadStatus.Unavailable);
        Require(await client.ReadOwnAsync(a, A1, Booking, ct) == new BookingObjectRead(ScopedReadStatus.Found, own) &&
                await client.ReadOwnAsync(b, A1, Booking, ct) == new BookingObjectRead(ScopedReadStatus.Found, otherClub),
            "Одинаковые локальные ID должны возвращать свою бронь в каждом клубе.");
        Require(await client.ReadOwnAsync(a, A1, Id("40000000", 1), ct) == unavailable &&
                await client.ReadOwnAsync(a, A2, Booking, ct) == unavailable &&
                Denied(await client.ReadOwnListAsync(a, A2, 1, null, null, ct)) &&
                await client.ReadOwnAsync(Scope(A, OldSession), A1, Booking, ct) == unavailable,
            "Нужна явная связь с клиентом именно этой площадки, совпадения ID недостаточно.");
        Require(await client.ReadOwnAsync(Scope(A, a.Session.SessionId), A1, Booking, ct) == unavailable &&
                await client.ReadOwnAsync(a with { Session = new(b.Session.SessionId, a.Session.Scope) }, A1, Booking, ct) == unavailable &&
                await client.ReadOwnAsync(a with { RegisteredPublicId = "fixture-b" }, A1, Booking, ct) == unavailable,
            "Чужие субъект, сессия или маршрут не должны давать клиентское чтение.");
        Require(await admin.ReadObservedAsync(a, A1, Booking, ct) is
                    { Response.Status: ScopedReadStatus.Unavailable, Response.Row: null, Phase: PostgresReadPhase.NoFinalCheck } &&
                Denied(await admin.ReadListAsync(a, A1, 1, null, null, ct)) &&
                await move.MoveObservedAsync(a, Command(Item2, 1, "d2-client"), ct) is
                    { Result.Status: VenueBookingMoveStatus.Unavailable, Result.Receipt: null, Phase: VenueBookingMovePhase.FirstAccessDenied },
            "Связь с клиентом не даёт права администратора читать календарь или переносить бронь.");

        // Последняя строка своя. В 257 чужих строках client_id совпадает с ID аккаунта.
        var ids = Enumerable.Range(1, 258).Select(i => Id("44000000", i)).ToArray();
        var extra = new BookingReadRow(ids[^1], new(own.Window.End, start.AddHours(2)), ReadBookingState.Held);
        await ChangeBookingsAsync(remove: false);
        try
        {
            var first = await client.ReadOwnListAsync(a, A1, 1, null, null, ct);
            var cursor = first.Next ?? throw new ProofFailure("Нет продолжения списка клиента A1.");
            var second = await client.ReadOwnListAsync(a, A1, 1, null, cursor, ct);
            Require(cursor.Position.View == BookingReadView.ClientOwn &&
                    first is { Status: ScopedReadStatus.Found, Rows: [var left] } && left == own &&
                    second is { Status: ScopedReadStatus.Found, Rows: [var right], Next: null } && right == extra,
                "Чужие брони A1 должны исключаться до лимита и пагинации.");
            var window = new ScheduleWindow(extra.Window.Start, extra.Window.Start.AddMinutes(30));
            Require(await client.ReadOwnWindowAsync(a, A1, window, 2, null, null, ct) is
                        { Status: ScopedReadStatus.Found, Rows: [var row], Next: null } && row == extra &&
                    Denied(await client.ReadOwnWindowAsync(a, A1, window with { Start = start }, 1, null, cursor, ct)) &&
                    Denied(await client.ReadOwnListAsync(b, A1, 1, null, cursor, ct)),
                "В окне нужна своя бронь целиком, без переноса курсора между запросами и клубами.");

            await using (var tx = await block.BeginTransactionAsync(ct))
            {
                await SetControlScopeAsync(block, tx, ct);
                await using var table = new NpgsqlCommand("LOCK TABLE migo_c1_read.booking IN ACCESS EXCLUSIVE MODE", block, tx);
                await table.ExecuteNonQueryAsync(ct);
                var pending = client.ReadOwnListObservedAsync(a, A1, null, 1, null, null, ct).AsTask();
                await ObserveWaitAsync(observe, clientPid, block.ProcessID, advisory: false, pending, ct);
                await ChangeLinkAsync(tx, revoke: true);
                await tx.CommitAsync(ct);
                var denied = await pending;
                Require(denied.Phase == PostgresReadPhase.FinalMissing && Denied(denied.Response) &&
                        await client.ReadOwnAsync(a, A1, Booking, ct) == unavailable &&
                        await client.ReadOwnAsync(b, A1, Booking, ct) == new BookingObjectRead(ScopedReadStatus.Found, otherClub),
                    "Отзыв между проверками должен закрыть выдачу A1, сохранив связь B1.");
                await CheckClientRlsAsync(source, revoked: true, ct);
            }
            await using (var tx = await block.BeginTransactionAsync(ct))
            {
                await SetControlScopeAsync(block, tx, ct);
                await ChangeLinkAsync(tx, revoke: false);
                await tx.CommitAsync(ct);
            }
            var fresh = await client.ReadOwnListAsync(a, A1, 1, null, null, ct);
            Require(fresh is { Status: ScopedReadStatus.Found, Rows: [var restored], Next: { } next } && restored == own &&
                    next.Position.DataRevision == cursor.Position.DataRevision &&
                    next.Position.AccessRevision != cursor.Position.AccessRevision &&
                    Denied(await client.ReadOwnListAsync(a, A1, 1, null, cursor, ct)),
                "При неизменных бронях новая связь не должна восстанавливать старое продолжение.");
        }
        finally
        {
            await ChangeBookingsAsync(remove: true);
        }

        async Task ChangeLinkAsync(NpgsqlTransaction tx, bool revoke)
        {
            await using var q = new NpgsqlCommand(revoke ? """
                UPDATE migo_d2_scope.client_admission SET revoked_at=clock_timestamp()
                WHERE tenant_id=@tenant AND account_id=@account AND admission_id=@admission
                    AND venue_id=@venue AND client_id=@client AND revoked_at IS NULL
                """ : """
                INSERT INTO migo_d2_scope.client_admission(tenant_id,account_id,admission_id,venue_id,client_id)
                VALUES (@tenant,@account,@admission,@venue,@client)
                """, block, tx);
            q.Parameters.AddWithValue("tenant", A);
            q.Parameters.AddWithValue("account", account);
            q.Parameters.AddWithValue("admission", Id("70000000", 9));
            q.Parameters.AddWithValue("venue", A1);
            q.Parameters.AddWithValue("client", Account);
            Require(await q.ExecuteNonQueryAsync(ct) == 1, "Не подтверждена смена связи клиента A1.");
        }

        async Task ChangeBookingsAsync(bool remove)
        {
            await using var tx = await block.BeginTransactionAsync(ct);
            await SetControlScopeAsync(block, tx, ct);
            await using var q = new NpgsqlCommand(remove ? """
                DELETE FROM migo_c1_read.booking WHERE tenant_id=@tenant AND venue_id=@venue AND id=ANY(@ids)
                """ : """
                INSERT INTO migo_c1_read.booking(tenant_id,venue_id,id,client_id,starts_at,ends_at,state)
                SELECT @tenant,@venue,id,CASE WHEN id=@extra THEN @client ELSE @account END,@start,@end,1
                FROM unnest(@ids) AS fixture(id)
                """, block, tx);
            q.Parameters.AddWithValue("tenant", A);
            q.Parameters.AddWithValue("venue", A1);
            q.Parameters.AddWithValue("ids", ids);
            if (!remove)
            {
                q.Parameters.AddWithValue("extra", extra.Id);
                q.Parameters.AddWithValue("client", Account);
                q.Parameters.AddWithValue("account", account);
                q.Parameters.AddWithValue("start", extra.Window.Start);
                q.Parameters.AddWithValue("end", extra.Window.End);
            }
            Require(await q.ExecuteNonQueryAsync(ct) == ids.Length, "Не совпало число тестовых броней клиента A1.");
            await tx.CommitAsync(ct);
        }
    }
}
