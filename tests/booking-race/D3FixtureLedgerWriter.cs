using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal readonly record struct D3Resource(Guid Resource, Guid Requirement, Guid Allocation, int Before, int After);
internal readonly record struct D3Request(Guid Booking, Guid Snapshot, DateTimeOffset Start, DateTimeOffset End,
    D3Resource Court, D3Resource? Coach);
internal readonly record struct D3Outcome(bool Confirmed, bool InsertedCourt);

// Только тестовая запись CreateConfirmed. Не выполняет правила availability, авторизацию D2, удержание или перенос.
internal static class D3FixtureLedgerWriter
{
    internal static async Task<D3Outcome> ConfirmAsync(NpgsqlConnection c, FixtureScope scope, D3Request request,
        CancellationToken ct, Func<CancellationToken, Task>? beforeCommit = null)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        var insertedCourt = false;
        try
        {
            await SetScopeAndLockAsync(c, tx, scope, request, ct);
            await InsertRootAndSnapshotAsync(c, tx, scope, request, ct);
            await InsertResourceAsync(c, tx, scope, request, request.Court, "court", ct);
            insertedCourt = true;
            if (request.Coach is { } coach)
                await InsertResourceAsync(c, tx, scope, request, coach, "coach", ct);
            if (beforeCommit is not null)
                await beforeCommit(ct);
            await tx.CommitAsync(ct);
            return new(true, insertedCourt);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ExclusionViolation &&
                                              error.ConstraintName == "d3_no_overlap")
        {
            await tx.RollbackAsync(ct);
            return new(false, insertedCourt);
        }
    }

    internal static async Task SetScopeAndLockAsync(NpgsqlConnection c, NpgsqlTransaction tx, FixtureScope scope,
        D3Request request, CancellationToken ct)
    {
        await using (var bind = new NpgsqlCommand("""
            SELECT pg_catalog.set_config('migo.tenant_id',@tenant,true),
                   pg_catalog.set_config('lock_timeout','2500ms',true)
            """, c, tx))
        {
            bind.Parameters.AddWithValue("tenant", scope.Tenant.ToString("D"));
            await bind.ExecuteNonQueryAsync(ct);
        }

        // Хеши могут совпасть у разных UUID. Согласованный порядок задают именно PostgreSQL lock IDs,
        // а не исходные строки. Не выдаём UPDATE на каталог ради блокировок одноразовой пробы.
        var ids = request.Coach is { } coach ? new[] { request.Court.Resource, coach.Resource } : [request.Court.Resource];
        var rawKeys = new List<int>(ids.Length);
        await using (var map = new NpgsqlCommand("""
            SELECT pg_catalog.hashtext(@tenant||':'||r.id::text) FROM unnest(@resources::uuid[]) AS r(id)
            """, c, tx))
        {
            map.Parameters.AddWithValue("tenant", scope.Tenant.ToString("D"));
            map.Parameters.AddWithValue("resources", ids);
            await using var rows = await map.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                rawKeys.Add(rows.GetInt32(0));
        }
        if (rawKeys.Count != ids.Length)
            throw new ProofFailure("Не получены PostgreSQL lock keys для всех выбранных ресурсов.");
        await using var gate = new NpgsqlCommand("""
            /* d3-resource-lock */
            SELECT pg_catalog.pg_advisory_xact_lock(184161053,@resource_key)
            """, c, tx);
        var resource = gate.Parameters.Add("resource_key", NpgsqlTypes.NpgsqlDbType.Integer);
        foreach (var key in OrderedLockKeys(rawKeys))
        {
            resource.Value = key;
            await gate.ExecuteNonQueryAsync(ct);
        }
    }

    internal static int[] OrderedLockKeys(IEnumerable<int> sources) => sources.Distinct().Order().ToArray();

    internal static async Task InsertRootAndSnapshotAsync(NpgsqlConnection c, NpgsqlTransaction tx, FixtureScope scope,
        D3Request request, CancellationToken ct, string gameBounds = "[)")
    {
        await using var q = new NpgsqlCommand("""
            INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state)
            VALUES (@tenant,@booking,@snapshot,'confirmed');
            INSERT INTO migo_booking.booking_snapshot(tenant_id,booking_id,id,version,venue_id,game,coach_required)
            VALUES (@tenant,@booking,@snapshot,1,@venue,tstzrange(@start,@end,@bounds),@pair);
            """, c, tx);
        AddCommon(q, scope, request);
        q.Parameters.AddWithValue("bounds", gameBounds);
        q.Parameters.AddWithValue("pair", request.Coach is not null);
        if (await q.ExecuteNonQueryAsync(ct) != 2)
            throw new ProofFailure("D3 не создала один root и один snapshot.");
    }

    internal static async Task InsertResourceAsync(NpgsqlConnection c, NpgsqlTransaction tx, FixtureScope scope,
        D3Request request, D3Resource resource, string kind, CancellationToken ct, bool wrongRange = false, bool requirementOnly = false)
    {
        await using var q = new NpgsqlCommand("""
            WITH required AS (
              INSERT INTO migo_booking.snapshot_requirement
                  (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds)
              VALUES (@tenant,@booking,@snapshot,@requirement,@venue,@kind,tstzrange(@start,@end,'[)'),@before,@after)
              RETURNING during
            )
            INSERT INTO migo_booking.allocation(tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
            SELECT @tenant,@allocation,@venue,@resource,@kind,
                CASE WHEN @wrong THEN tstzrange(lower(during),upper(during)+interval '1 second','[)') ELSE during END,
                'confirmed',@booking,@snapshot,@requirement FROM required WHERE NOT @requirementOnly
            """, c, tx);
        AddCommon(q, scope, request);
        q.Parameters.AddWithValue("kind", kind);
        q.Parameters.AddWithValue("resource", resource.Resource);
        q.Parameters.AddWithValue("allocation", resource.Allocation);
        q.Parameters.AddWithValue("requirement", resource.Requirement);
        q.Parameters.AddWithValue("before", resource.Before);
        q.Parameters.AddWithValue("after", resource.After);
        q.Parameters.AddWithValue("wrong", wrongRange);
        q.Parameters.AddWithValue("requirementOnly", requirementOnly);
        if (await q.ExecuteNonQueryAsync(ct) != (requirementOnly ? 0 : 1))
            throw new ProofFailure("D3 не создала точное типизированное назначение.");
    }

    private static void AddCommon(NpgsqlCommand q, FixtureScope scope, D3Request request)
    {
        q.Parameters.AddWithValue("tenant", scope.Tenant);
        q.Parameters.AddWithValue("venue", scope.Venue);
        q.Parameters.AddWithValue("booking", request.Booking);
        q.Parameters.AddWithValue("snapshot", request.Snapshot);
        q.Parameters.AddWithValue("start", request.Start);
        q.Parameters.AddWithValue("end", request.End);
    }
}
