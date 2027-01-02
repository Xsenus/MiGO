using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static async Task CheckCalendarHistoryAsync(PostgresVenueBookingRead read, VerifiedVenueCalendarContext b,
        NpgsqlConnection control, NpgsqlDataSource reader, CancellationToken ct)
    {
        var day = new DateTimeOffset(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var start = day.AddHours(14);
        var week = new ScheduleWindow(day, day + ScheduleReadLimits.WindowSpan);
        var history = new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);
        const int batch = 1000;
        var inserted = 0;
        try
        {
            // Короткие транзакции, чтобы не копить 10 000 обновлений одной строки ревизии до COMMIT.
            while (inserted < 10_000)
            {
                await ChangeHistoryAsync(inserted, remove: false);
                inserted += batch;
            }
            await using (var analyze = new NpgsqlCommand("ANALYZE migo_c1_read.booking", control))
                await analyze.ExecuteNonQueryAsync(ct);

            var page = await read.ReadWindowAsync(b, A1, week, 2, null, null, ct);
            var original = new BookingReadRow(Id("40000000", 1), new(start, start.AddHours(1)), ReadBookingState.Confirmed);
            Require(page is { Status: ScopedReadStatus.Found, Rows: [var one, var two], Next: null } &&
                    one == original && two == (original with { Id = Booking }),
                "Архив не должен менять две актуальные брони B1.");
            var past = new ScheduleWindow(history.AddMinutes(90), history.AddMinutes(90) + ScheduleReadLimits.WindowSpan);
            var old = await read.ReadWindowAsync(b, A1, past, 2, null, null, ct);
            Require(old is { Status: ScopedReadStatus.Found, Rows: [var left, var right], Next: not null } &&
                    left.Id == Id("43000000", 1) && right.Id == Id("43000000", 2) &&
                    Denied(await read.ReadWindowAsync(Scope(A, OldSession), A1, past, 2, null, null, ct)),
                "История B1 должна читаться только при действующем назначении.");

            await CheckWindowPlanAsync(reader, b, week, ct);
        }
        finally
        {
            for (var offset = 0; offset < inserted; offset += batch)
                await ChangeHistoryAsync(offset, remove: true);
        }

        async Task ChangeHistoryAsync(int offset, bool remove)
        {
            await using var tx = await control.BeginTransactionAsync(ct);
            await SetControlScopeAsync(control, tx, ct, B);
            await using var command = new NpgsqlCommand(remove ? """
                DELETE FROM migo_c1_read.booking
                WHERE tenant_id=@tenant AND venue_id=@venue AND client_id=@account AND id=ANY(@ids)
                """ : """
                INSERT INTO migo_c1_read.booking(tenant_id,venue_id,id,client_id,starts_at,ends_at,state)
                SELECT @tenant,@venue,id,@account,@base + n * interval '1 hour',@base + (n+1) * interval '1 hour',2
                FROM unnest(@ids) WITH ORDINALITY AS rows(id,n)
                """, control, tx);
            command.Parameters.AddWithValue("tenant", B);
            command.Parameters.AddWithValue("venue", A1);
            command.Parameters.AddWithValue("account", Account);
            command.Parameters.AddWithValue("ids", Enumerable.Range(offset + 1, batch).Select(i => Id("43000000", i)).ToArray());
            if (!remove)
                command.Parameters.AddWithValue("base", history.AddHours(offset));
            Require(await command.ExecuteNonQueryAsync(ct) == batch, "Не совпало число строк истории B1.");
            await tx.CommitAsync(ct);
        }
    }

    private static async Task CheckWindowPlanAsync(NpgsqlDataSource reader, VerifiedVenueCalendarContext b,
        ScheduleWindow week, CancellationToken ct)
    {
        await using var connection = await reader.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
            await mode.ExecuteNonQueryAsync(ct);
        var selection = new BookingSelection(new(B, RoleScopeKind.Venue, A1), Account);
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(connection, tx, b.Session.Scope, VenueSessionAuthority.Durable, ct),
            "Не установлена область D2 для проверки плана.");
        var stamp = await PostgresVenueAuthority.ObserveAsync(connection, tx, selection, b.Session.SessionId,
            VenueSessionAuthority.Durable, ct) ?? throw new ProofFailure("Нет действующего назначения B1 для проверки плана.");

        const string explain = "EXPLAIN (ANALYZE, BUFFERS, SETTINGS, TIMING OFF, FORMAT JSON) ";
        await using var command = new NpgsqlCommand(explain + PostgresVenueBookingRead.WindowSql, connection, tx);
        PostgresVenueAuthority.AddScope(command, selection);
        command.Parameters.AddWithValue("revision", stamp.Data);
        command.Parameters.AddWithValue("since", week.Start);
        command.Parameters.AddWithValue("until", week.End);
        command.Parameters.AddWithValue("take", ScopedBookingReader.ListTake);
        using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct)
            ?? throw new ProofFailure("Нет плана календаря D2.")));
        var root = plan.RootElement[0].GetProperty("Plan");
        // PostgreSQL 18 выводит среднее число строк за цикл, в том числе дробным числом.
        Require(root.GetProperty("Actual Rows").GetDouble() == 2 && UsedWindowIndex(root),
            "Актуальная неделя B1 должна отсекать историю по индексу периода.");
        await tx.CommitAsync(ct);

        // Не фиксируем конкретный способ соединения, порядок дочерних узлов и время выполнения.
        static bool UsedWindowIndex(JsonElement node)
        {
            if (node.TryGetProperty("Index Name", out var name) && name.GetString() == "d2_booking_calendar_window" &&
                node.GetProperty("Actual Loops").GetDouble() > 0 && node.TryGetProperty("Index Cond", out var condition) &&
                condition.GetString() is { } predicate && predicate.Contains("tenant_id", StringComparison.Ordinal) &&
                predicate.Contains("venue_id", StringComparison.Ordinal) && predicate.Contains("ends_at", StringComparison.Ordinal))
                return true;

            return node.TryGetProperty("Plans", out var children) && children.EnumerateArray().Any(UsedWindowIndex);
        }
    }
}
