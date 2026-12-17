using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal enum D6Outcome { Held, Busy, Unavailable, Indeterminate }
internal readonly record struct D6ClockWitness(int Pid, string Xid, DateTimeOffset Observed);
internal readonly record struct D6Result(D6Outcome Outcome, int Attempts, int Expired = 0, bool InsertedCourt = false);

// Только синтетический writer; разрешения D2/D4, recurrence/availability и settle здесь не моделируются.
// Использует одну физическую книгу и тот же порядок блокировок, что D4 для новых записей.
internal static class D6FixtureHoldWriter
{
    private const int MaxAttempts = 3;
    private const int MaxHolds = 16;

    internal static async Task<D6Result> HoldAsync(NpgsqlConnection c, FixtureScope scope, D3Request request,
        CancellationToken cancellation, TimeSpan? proofTtl = null,
        Action<D6ClockWitness>? afterFirstAllocation = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(7));
        var ct = budget.Token;
        var original = request.Coach is { } coach ? new[] { request.Court.Resource, coach.Resource } : [request.Court.Resource];
        var lockSet = original.ToHashSet();
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var committing = false;
            var insertedCourt = false;
            try
            {
                await using var tx = await c.BeginTransactionAsync(ct);
                await BindAsync(c, tx, scope.Tenant, ct);
                await using (var authorized = new NpgsqlCommand("SELECT migo_d6_fixture.allowed_tenant()=@tenant",c,tx))
                {
                    authorized.Parameters.AddWithValue("tenant",scope.Tenant);
                    if (await authorized.ExecuteScalarAsync(ct) is not true)
                        return new(D6Outcome.Unavailable,attempt);
                }
                await LockTenantAsync(c, tx, scope.Tenant, ct);
                if (afterFirstAllocation is not null)
                    _ = await XidAsync(c,tx,ct); // Только witness: xid виден наблюдателю ещё до фактического ожидания ресурса.
                await PostgresLedgerInsert.LockAsync(c, tx, scope.Tenant, lockSet.ToArray(), ct);
                var holds = await ConflictingHoldsAsync(c, tx, scope, request, ct);
                if (holds.Count > MaxHolds)
                    return new(D6Outcome.Unavailable, attempt);
                // Полный старый комплект может включать другой корт или тренера.
                // Нельзя добирать ключи в этой tx: даже UUID в одном порядке не означают тот же порядок integer locks.
                if (holds.SelectMany(x => x.Resources).Any(resource => !lockSet.Contains(resource)))
                {
                    lockSet.UnionWith(holds.SelectMany(x => x.Resources));
                    await tx.RollbackAsync(ct);
                    continue;
                }
                if (holds.Any(x => x.Resources.Length is < 1 or > 2))
                    return new(D6Outcome.Unavailable, attempt);
                // Parent rows перед изменением allocations, по PostgreSQL-порядку id из SELECT.
                foreach (var old in holds)
                    if (!await LockParentAsync(c, tx, scope.Tenant, old, ct))
                        return new(D6Outcome.Unavailable, attempt);
                var observed = await ClockAsync(c, tx, ct);
                if (holds.Any(x => x.Expires > observed))
                    return new(D6Outcome.Busy, attempt);
                foreach (var old in holds)
                    await ExpireAsync(c, tx, scope.Tenant, old, observed, ct);

                var header = new LedgerInsertHeader(scope.Tenant, scope.Venue, request.Booking, request.Snapshot,
                    request.Start, request.End, request.Coach is not null);
                var ttl = proofTtl ?? TimeSpan.FromMinutes(5);
                await PostgresLedgerInsert.InsertHoldHeaderAsync(c, tx, header, observed.Add(ttl), ct);
                await InsertAsync(request.Court, false);
                insertedCourt = true;
                if (afterFirstAllocation is not null)
                    afterFirstAllocation(new(c.ProcessID,await XidAsync(c,tx,ct),observed));
                if (request.Coach is { } chosen)
                    await InsertAsync(chosen, true);
                ct.ThrowIfCancellationRequested();
                committing = true;
                await tx.CommitAsync(ct);
                return new(D6Outcome.Held, attempt, holds.Count, insertedCourt);

                Task InsertAsync(D3Resource resource, bool isCoach) => PostgresLedgerInsert.InsertAllocationAsync(c, tx, header,
                    new(resource.Resource, resource.Requirement, resource.Allocation, resource.Before, resource.After), isCoach, ct, held:true);
            }
            catch (PostgresException ex) when (!committing && ex.SqlState == PostgresErrorCodes.ExclusionViolation &&
                                                ex.ConstraintName == "d3_no_overlap")
            {
                // При выходе из await using новая пара и любые release старых записей уже откатились.
                return new(D6Outcome.Busy, attempt, InsertedCourt:insertedCourt);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
            {
                if (committing)
                    return new(D6Outcome.Indeterminate, attempt); // Не повторяем неизвестный COMMIT.
                cancellation.ThrowIfCancellationRequested();
                return new(D6Outcome.Unavailable, attempt);
            }
        }
        return new(D6Outcome.Unavailable, MaxAttempts);
    }

    internal static async Task BindAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT pg_catalog.set_config('migo.tenant_id',@tenant,true),
                   pg_catalog.set_config('lock_timeout','2500ms',true)
            """, c, tx);
        q.Parameters.AddWithValue("tenant",tenant.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
    }

    internal static async Task LockTenantAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, CancellationToken ct)
    {
        // Те же namespace и PostgreSQL hash, что migo_c2_gate.lock_current_tenant().
        // RLS отдельно связывает verified fixture LOGIN со строго одним tenant независимо от этого GUC.
        await using var q = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(184161052,pg_catalog.hashtext(@tenant))", c, tx);
        q.Parameters.AddWithValue("tenant",tenant.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<DateTimeOffset> ClockAsync(NpgsqlConnection c, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()", c, tx);
        await using var rows = await q.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct))
            throw new InvalidOperationException("Не получено время PG18.");
        return rows.GetFieldValue<DateTimeOffset>(0);
    }

    private static async Task<string> XidAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT pg_catalog.pg_current_xact_id()::xid::text",c,tx);
        return (await q.ExecuteScalarAsync(ct) as string) ??
            throw new InvalidOperationException("Не получен xid физической транзакции D6A.");
    }

    private sealed record OldHold(Guid Booking, Guid Snapshot, DateTimeOffset Expires, Guid[] Resources);

    private static async Task<List<OldHold>> ConflictingHoldsAsync(NpgsqlConnection c, NpgsqlTransaction tx, FixtureScope scope,
        D3Request request, CancellationToken ct)
    {
        // Сначала только пересечённые полные интервалы целевых ресурсов; затем весь их исходный комплект (включая чужую venue
        // того же клуба у общего тренера). Записи от чужого tenant и непересекающиеся удержания не выбираются.
        await using var q = new NpgsqlCommand("""
            WITH requested AS (
                SELECT id,tstzrange(lo,hi,'[)') AS during
                FROM unnest(@resources::uuid[],@lower::timestamptz[],@upper::timestamptz[]) AS r(id,lo,hi)
            ), candidates AS MATERIALIZED (
                SELECT DISTINCT a.booking_id,a.snapshot_id FROM migo_booking.allocation a JOIN requested r
                    ON r.id=a.resource_id AND a.during && r.during
                WHERE a.tenant_id=@tenant AND a.state='held'
                ORDER BY a.booking_id,a.snapshot_id LIMIT @take
            )
            SELECT b.id,b.current_snapshot_id,b.expires_at,
                   ARRAY(SELECT a.resource_id FROM migo_booking.allocation a
                         WHERE (a.tenant_id,a.booking_id,a.snapshot_id)=(b.tenant_id,b.id,b.current_snapshot_id)
                           AND a.state='held' ORDER BY a.resource_id LIMIT 3)
            FROM candidates k JOIN migo_booking.booking b
              ON (b.tenant_id,b.id,b.current_snapshot_id)=(@tenant,k.booking_id,k.snapshot_id) AND b.state='held'
            ORDER BY b.id
            """, c, tx);
        D3Resource[] resources = request.Coach is { } coach ? [request.Court,coach] : [request.Court];
        q.Parameters.AddWithValue("tenant",scope.Tenant);
        q.Parameters.AddWithValue("resources",resources.Select(x=>x.Resource).ToArray());
        q.Parameters.AddWithValue("lower",resources.Select(x=>request.Start.AddSeconds(-x.Before)).ToArray());
        q.Parameters.AddWithValue("upper",resources.Select(x=>request.End.AddSeconds(x.After)).ToArray());
        q.Parameters.AddWithValue("take",MaxHolds+1);
        var result=new List<OldHold>();
        await using var rows=await q.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            result.Add(new(rows.GetGuid(0),rows.GetGuid(1),rows.GetFieldValue<DateTimeOffset>(2),rows.GetFieldValue<Guid[]>(3)));
        return result;
    }

    private static async Task<bool> LockParentAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, OldHold row,
        CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT true FROM migo_booking.booking WHERE (tenant_id,id,current_snapshot_id)=(@tenant,@booking,@snapshot)
              AND state='held' AND expires_at=@expiry FOR UPDATE
            """, c, tx);
        BindOld(q,tenant,row);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task ExpireAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, OldHold row,
        DateTimeOffset observed, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            UPDATE migo_booking.booking SET state='expired'
            WHERE (tenant_id,id,current_snapshot_id)=(@tenant,@booking,@snapshot)
              AND state='held' AND expires_at=@expiry AND expires_at<=@observed;
            UPDATE migo_booking.allocation SET state='released'
            WHERE (tenant_id,booking_id,snapshot_id)=(@tenant,@booking,@snapshot) AND state='held'
            """, c, tx);
        BindOld(q,tenant,row);
        q.Parameters.AddWithValue("observed",observed);
        if (await q.ExecuteNonQueryAsync(ct) != 1 + row.Resources.Length)
            throw new InvalidOperationException("Истечение D6 не затронуло точный полный комплект.");
    }

    private static void BindOld(NpgsqlCommand q, Guid tenant, OldHold row)
    {
        q.Parameters.AddWithValue("tenant",tenant);
        q.Parameters.AddWithValue("booking",row.Booking);
        q.Parameters.AddWithValue("snapshot",row.Snapshot);
        q.Parameters.AddWithValue("expiry",row.Expires);
    }
}
