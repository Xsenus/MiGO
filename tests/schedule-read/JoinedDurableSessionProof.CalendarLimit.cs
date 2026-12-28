using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static async Task CheckCalendarLimitAsync(PostgresVenueBookingRead read, VerifiedVenueCalendarContext b,
        NpgsqlConnection control, CancellationToken ct)
    {
        // В B1 обе исходные брони Confirmed занимают 14:00–15:00 UTC.
        var start = new DateTimeOffset(2030, 1, 2, 14, 0, 0, TimeSpan.Zero);
        var window = new ScheduleWindow(start.AddMinutes(15), start.AddMinutes(45));
        Guid[] original = [Id("40000000", 1), Booking];
        var added = new List<Guid>();
        const int size = ScopedBookingReader.MaxPage;
        await ChangeAsync(Enumerable.Range(1, 254).Select(i => Id("41000000", i)).ToArray());
        try
        {
            Guid[] expected = [.. original, .. added];
            await CheckPagesAsync(expected, null);
            await CheckWindowCursorAsync(read, b, window, ct);

            // Вне окна три дополнительных брони. Порядок ID намеренно отличается от порядка начала.
            var earlier = Id("42000000", 3);
            var later = Id("42000000", 1);
            var last = Id("42000000", 2);
            await ChangeAsync([earlier], hours: 2);
            foreach (var filter in new ReadBookingState?[] { null, ReadBookingState.Confirmed })
                Require(Denied(await read.ReadListAsync(b, A1, size, filter, null, ct)),
                    "При 257 кандидатах нельзя выдавать даже отфильтрованную страницу B1.");
            await CheckPagesAsync(expected, window);

            await ChangeAsync([Id("41000000", 255)]);
            foreach (var filter in new ReadBookingState?[] { null, ReadBookingState.Confirmed })
                Require(Denied(await read.ReadWindowAsync(b, A1, window, size, filter, null, ct)),
                    "При 257 кандидатах в окне нельзя выдавать даже отфильтрованную страницу B1.");
            await ChangeAsync([last, later], hours: 3);
            await CheckWindowEdgesAsync(read, b, start, earlier, later, last, ct);
        }
        finally
        {
            await ChangeAsync(added.ToArray(), remove: true);
        }

        async Task CheckPagesAsync(Guid[] expected, ScheduleWindow? bounds)
        {
            VenueCalendarCursor? cursor = null;
            for (var offset = 0; offset < expected.Length; offset += size)
            {
                var page = bounds is { } range
                    ? await read.ReadWindowAsync(b, A1, range, size, null, cursor, ct)
                    : await read.ReadListAsync(b, A1, size, null, cursor, ct);
                Require(page is { Status: ScopedReadStatus.Found, Rows: { } rows } &&
                        rows.Select(row => row.Id).SequenceEqual(expected.Skip(offset).Take(size)) &&
                        (page.Next is not null) == (offset + size < expected.Length),
                    "На границе 256 нужны все брони B1 по порядку без дублей и пропусков.");
                cursor = page.Next;
            }
            var filtered = bounds is { } period
                ? await read.ReadWindowAsync(b, A1, period, size, ReadBookingState.Confirmed, null, ct)
                : await read.ReadListAsync(b, A1, size, ReadBookingState.Confirmed, null, ct);
            Require(filtered is { Status: ScopedReadStatus.Found, Rows: { } confirmed, Next: null } &&
                    confirmed.Select(row => row.Id).SequenceEqual(original), "В B1 ожидались две подтверждённые брони.");
        }

        async Task ChangeAsync(Guid[] ids, bool remove = false, int hours = 0)
        {
            await using var tx = await control.BeginTransactionAsync(ct);
            await SetControlScopeAsync(control, tx, ct, B);
            await using var q = new NpgsqlCommand(remove ? """
                DELETE FROM migo_c1_read.booking
                WHERE tenant_id=@tenant AND venue_id=@venue AND client_id=@client AND id=ANY(@ids)
                """ : """
                INSERT INTO migo_c1_read.booking(tenant_id,venue_id,id,client_id,starts_at,ends_at,state)
                SELECT @tenant,@venue,id,@client,@start,@start + INTERVAL '1 hour',1
                FROM unnest(@ids) AS fixture(id)
                """, control, tx);
            q.Parameters.AddWithValue("tenant", B);
            q.Parameters.AddWithValue("venue", A1);
            q.Parameters.AddWithValue("client", Account);
            q.Parameters.AddWithValue("ids", ids);
            if (!remove)
                q.Parameters.AddWithValue("start", start.AddHours(hours));
            Require(await q.ExecuteNonQueryAsync(ct) == ids.Length, "Не совпало число тестовых броней B1.");
            await tx.CommitAsync(ct);
            if (!remove)
                added.AddRange(ids);
        }
    }
}
