using System.Text.Json;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static bool Denied(VenueCalendarList page) =>
        page is { Status: ScopedReadStatus.Unavailable, Rows: null, Next: null };

    private static async Task<VenueCalendarCursor> CheckCalendarAsync(PostgresVenueBookingRead read,
        VerifiedVenueCalendarContext b, NpgsqlConnection observe, NpgsqlConnection block, int readPid, CancellationToken ct)
    {
        var first = await read.ReadListAsync(b, A1, 1, null, null, ct);
        var cursor = first.Next ?? throw new ProofFailure("У B1 нет продолжения календаря.");
        var second = await read.ReadListAsync(b, A1, 1, null, cursor, ct);
        var start = new DateTimeOffset(2030, 1, 2, 14, 0, 0, TimeSpan.Zero);
        Require(first is { Status: ScopedReadStatus.Found, Rows: [var left] } &&
                second is { Status: ScopedReadStatus.Found, Rows: [var right], Next: null } &&
                left == new BookingReadRow(Id("40000000", 1), new(start, start.AddHours(1)), ReadBookingState.Confirmed) &&
                right == (left with { Id = Booking }),
            "Две страницы B1 с одинаковым началом должны содержать ровно свои записи в порядке ID.");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(first));
        Require(json.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(["Rows", "Status"]),
            "В публичную проекцию попало служебное продолжение.");
        Require(await read.ReadListAsync(b, A1, 1, ReadBookingState.Cancelled, null, ct) is
                { Status: ScopedReadStatus.Found, Rows.Count: 0, Next: null },
            "Пустая выборка по статусу должна отличаться от отказа.");
        Require(Denied(await read.ReadListAsync(b, A1, 1, ReadBookingState.Confirmed, cursor, ct)) &&
                Denied(await read.ReadListAsync(b, A1, 1, null, cursor with { Context = Scope(B, OldSession) }, ct)) &&
                Denied(await read.ReadListAsync(b, A1, 1, null, cursor with { Authority = null! }, ct)) &&
                Denied(await read.ReadListAsync(b, A1, 51, null, null, ct)) &&
                Denied(await read.ReadListAsync(Scope(A, OldSession), A1, 1, null, cursor, ct)),
            "Нельзя менять сессию, клуб, фильтр продолжения или превышать предел страницы.");

        // До ожидания уже прочитан действующий допуск. Запрещаем клуб до финальной SQL-проверки.
        await using (var tx = await block.BeginTransactionAsync(ct))
        {
            await using var table = new NpgsqlCommand("LOCK TABLE migo_c1_read.booking IN ACCESS EXCLUSIVE MODE", block, tx);
            await table.ExecuteNonQueryAsync(ct);
            var pending = read.ReadListObservedAsync(b, A1, null, 1, null, cursor, ct).AsTask();
            await ObserveWaitAsync(observe, readPid, block.ProcessID, advisory: false, pending, ct);
            await SetEnabledAsync(tx, false);
            await tx.CommitAsync(ct);
            var denied = await pending;
            Require(denied.Phase == PostgresReadPhase.FinalMissing && Denied(denied.Response),
                "При отключении клуба между двумя проверками должны исчезнуть строки и продолжение.");
        }
        await using (var tx = await block.BeginTransactionAsync(ct))
        {
            await SetEnabledAsync(tx, true);
            await tx.CommitAsync(ct);
        }
        Require(Denied(await read.ReadListAsync(b, A1, 1, null, cursor, ct)),
            "Повторное включение клуба не восстанавливает прежний курсор.");
        var fresh = await read.ReadListAsync(b, A1, 1, null, null, ct);
        return fresh.Next ?? throw new ProofFailure("После включения клуба требуется новый снимок календаря.");

        async Task SetEnabledAsync(NpgsqlTransaction tx, bool enabled)
        {
            await SetControlScopeAsync(block, tx, ct, B);
            await using var q = new NpgsqlCommand("""
                UPDATE migo_c1_read.tenant_state SET enabled=@enabled
                WHERE tenant_id=@tenant AND enabled<>@enabled
                """, block, tx);
            q.Parameters.AddWithValue("tenant", B);
            q.Parameters.AddWithValue("enabled", enabled);
            Require(await q.ExecuteNonQueryAsync(ct) == 1, "Не подтверждена смена состояния клуба B.");
        }
    }
}
