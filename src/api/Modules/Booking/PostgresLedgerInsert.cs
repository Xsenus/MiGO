using Npgsql;
using NpgsqlTypes;

namespace MiGO.Api.Modules.Booking;

internal readonly record struct LedgerInsertHeader(Guid Tenant, Guid Venue, Guid Booking, Guid Snapshot,
    DateTimeOffset Start, DateTimeOffset End, bool RequireCoach);
internal readonly record struct LedgerResourceInsert(Guid Resource, Guid Requirement, Guid Allocation, int Before, int After);
internal readonly record struct LedgerHolder(Guid Account, Guid Admission);

// Общие D3/D4 SQL-примитивы: заимствуют транзакцию, не выдают права, не открывают пул и не коммитят.
internal static class PostgresLedgerInsert
{
    internal static async Task LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, Guid[] ids,
        CancellationToken ct)
    {
        var keys = new List<int>(ids.Length);
        await using (var map = new NpgsqlCommand("""
            SELECT pg_catalog.hashtext(@tenant||':'||r.id::text) FROM unnest(@resources::uuid[]) AS r(id)
            """, c, tx))
        {
            map.Parameters.AddWithValue("tenant", tenant.ToString("D"));
            map.Parameters.AddWithValue("resources", ids);
            await using var rows = await map.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                keys.Add(rows.GetInt32(0));
        }
        if (keys.Count != ids.Length)
            throw new InvalidOperationException("Не получены PostgreSQL lock keys для всех выбранных ресурсов.");
        // Сортируются именно PostgreSQL lock IDs; хеш может совпасть у нескольких resource UUID.
        await using var gate = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(184161053,@resource_key)", c, tx);
        var resource = gate.Parameters.Add("resource_key", NpgsqlDbType.Integer);
        foreach (var key in OrderedKeys(keys))
        {
            resource.Value = key;
            await gate.ExecuteNonQueryAsync(ct);
        }
    }

    internal static int[] OrderedKeys(IEnumerable<int> sources) => sources.Distinct().Order().ToArray();

    internal static Task InsertHeaderAsync(NpgsqlConnection c, NpgsqlTransaction tx, LedgerInsertHeader h,
        CancellationToken ct) => InsertHeaderCoreAsync(c, tx, h, null, null, ct);

    internal static Task InsertHoldHeaderAsync(NpgsqlConnection c, NpgsqlTransaction tx, LedgerInsertHeader h,
        DateTimeOffset expiry, CancellationToken ct) => InsertHeaderCoreAsync(c, tx, h, expiry, null, ct);

    internal static Task InsertEnrolledHoldHeaderAsync(NpgsqlConnection c, NpgsqlTransaction tx, LedgerInsertHeader h,
        DateTimeOffset expiry, LedgerHolder verifiedHolder, CancellationToken ct) =>
        InsertHeaderCoreAsync(c, tx, h, expiry, verifiedHolder, ct);

    private static async Task InsertHeaderCoreAsync(NpgsqlConnection c, NpgsqlTransaction tx, LedgerInsertHeader h,
        DateTimeOffset? expiry, LedgerHolder? holder, CancellationToken ct)
    {
        // D3/D4 можно продолжать применять отдельно: их INSERT не ссылается на ещё отсутствующую колонку D6.
        var root = (expiry,holder) switch
        {
            (null,null) => "INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state) VALUES (@tenant,@booking,@snapshot,'confirmed');",
            ({ },null) => "INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state,expires_at) VALUES (@tenant,@booking,@snapshot,'held',@expiry);",
            ({ },{ }) => """
                INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id)
                VALUES (@tenant,@booking,@snapshot,'held',@expiry,@account,@admission,@venue);
                """,
            _ => throw new InvalidOperationException("Держатель может быть записан только при создании enrolled hold."),
        };
        await using var q = new NpgsqlCommand(root + "\n" + """
            INSERT INTO migo_booking.booking_snapshot(tenant_id,booking_id,id,version,venue_id,game,coach_required)
            VALUES (@tenant,@booking,@snapshot,1,@venue,tstzrange(@start,@end,'[)'),@pair);
            """, c, tx);
        Bind(q, h);
        q.Parameters.AddWithValue("pair", h.RequireCoach);
        if (expiry is { } until)
            q.Parameters.AddWithValue("expiry", until);
        if (holder is { } identity)
        {
            q.Parameters.AddWithValue("account", identity.Account);
            q.Parameters.AddWithValue("admission", identity.Admission);
        }
        if (await q.ExecuteNonQueryAsync(ct) != 2)
            throw new InvalidOperationException("Не создана одна новая запись с точным снимком.");
    }

    internal static async Task InsertAllocationAsync(NpgsqlConnection c, NpgsqlTransaction tx, LedgerInsertHeader h,
        LedgerResourceInsert r, bool coach, CancellationToken ct, bool held = false)
    {
        await using var q = new NpgsqlCommand("""
            WITH needed AS (
              INSERT INTO migo_booking.snapshot_requirement
                 (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds)
              VALUES (@tenant,@booking,@snapshot,@requirement,@venue,@kind,tstzrange(@start,@end,'[)'),@before,@after)
              RETURNING during
            )
            INSERT INTO migo_booking.allocation(tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
            SELECT @tenant,@allocation,@venue,@resource,@kind,during,@state,@booking,@snapshot,@requirement FROM needed
            """, c, tx);
        Bind(q, h);
        q.Parameters.AddWithValue("kind", coach ? "coach" : "court");
        q.Parameters.AddWithValue("state", held ? "held" : "confirmed");
        q.Parameters.AddWithValue("resource", r.Resource);
        q.Parameters.AddWithValue("requirement", r.Requirement);
        q.Parameters.AddWithValue("allocation", r.Allocation);
        q.Parameters.AddWithValue("before", r.Before);
        q.Parameters.AddWithValue("after", r.After);
        if (await q.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("Не создано точное типизированное назначение.");
    }

    private static void Bind(NpgsqlCommand q, LedgerInsertHeader h)
    {
        q.Parameters.AddWithValue("tenant", h.Tenant);
        q.Parameters.AddWithValue("venue", h.Venue);
        q.Parameters.AddWithValue("booking", h.Booking);
        q.Parameters.AddWithValue("snapshot", h.Snapshot);
        q.Parameters.AddWithValue("start", h.Start);
        q.Parameters.AddWithValue("end", h.End);
    }
}
