using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static async Task CheckCalendarLimitAsync(PostgresVenueBookingRead read, VerifiedVenueCalendarContext b,
        NpgsqlConnection control, CancellationToken ct)
    {
        // В B1 обе исходные брони Confirmed. Все добавленные Held начинаются в тот же момент.
        Guid[] original = [Id("40000000", 1), Booking];
        var added = Enumerable.Range(1, 254).Select(i => Id("41000000", i)).ToArray();
        await ChangeAsync(added);
        try
        {
            Guid[] expected = [.. original, .. added];
            VenueCalendarCursor? cursor = null;
            const int size = ScopedBookingReader.MaxPage;
            for (var offset = 0; offset < expected.Length; offset += size)
            {
                var page = await read.ReadListAsync(b, A1, size, null, cursor, ct);
                Require(page is { Status: ScopedReadStatus.Found, Rows: { } rows } &&
                        rows.Select(row => row.Id).SequenceEqual(expected.Skip(offset).Take(size)) &&
                        (page.Next is not null) == (offset + size < expected.Length),
                    "На границе 256 нужны все брони B1 по порядку без дублей и пропусков.");
                cursor = page.Next;
            }
            var filtered = await read.ReadListAsync(b, A1, size, ReadBookingState.Confirmed, null, ct);
            Require(filtered is { Status: ScopedReadStatus.Found, Rows: { } confirmed, Next: null } &&
                    confirmed.Select(row => row.Id).SequenceEqual(original), "В B1 ожидались две подтверждённые брони.");

            var extra = Id("41000000", 255);
            await ChangeAsync([extra]);
            added = [.. added, extra];
            foreach (var filter in new ReadBookingState?[] { null, ReadBookingState.Confirmed })
                Require(await read.ReadListAsync(b, A1, size, filter, null, ct) is
                        { Status: ScopedReadStatus.Unavailable, Rows: null, Next: null },
                    "При 257 кандидатах нельзя выдавать даже отфильтрованную страницу B1.");
        }
        finally
        {
            await ChangeAsync(added, remove: true);
        }

        async Task ChangeAsync(Guid[] ids, bool remove = false)
        {
            await using var tx = await control.BeginTransactionAsync(ct);
            await SetControlScopeAsync(control, tx, ct, B);
            await using var q = new NpgsqlCommand(remove ? """
                DELETE FROM migo_c1_read.booking
                WHERE tenant_id=@tenant AND venue_id=@venue AND client_id=@client AND id=ANY(@ids)
                """ : """
                INSERT INTO migo_c1_read.booking(tenant_id,venue_id,id,client_id,starts_at,ends_at,state)
                SELECT @tenant,@venue,id,@client,TIMESTAMPTZ '2030-01-02 14:00+00',TIMESTAMPTZ '2030-01-02 15:00+00',1
                FROM unnest(@ids) AS fixture(id)
                """, control, tx);
            q.Parameters.AddWithValue("tenant", B);
            q.Parameters.AddWithValue("venue", A1);
            q.Parameters.AddWithValue("client", Account);
            q.Parameters.AddWithValue("ids", ids);
            Require(await q.ExecuteNonQueryAsync(ct) == ids.Length, "Не совпало число тестовых броней B1.");
            await tx.CommitAsync(ct);
        }
    }
}
