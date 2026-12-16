using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal readonly record struct FixtureScope(Guid Tenant, Guid Venue);
internal readonly record struct PairRequest(int Id, Guid Court, Guid Coach, DateTimeOffset Start, DateTimeOffset End);
internal enum PairStatus { Confirmed, Busy, OutsideFixture }
internal readonly record struct PairOutcome(int Id, PairStatus Status, bool InsertedCourt);

internal static class FixtureBookingWriter
{
    // Этот писатель существует только в тестовом CLI. Scope фиксирован доверенной стороной пробы.
    internal static async Task<PairOutcome> ConfirmAsync(
        NpgsqlConnection connection, FixtureScope scope, PairRequest request, CancellationToken ct,
        Func<Task>? beforeFixtureCommit = null)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var insertedCourt = false;
        try
        {
            if (!await LockResourcesAsync(connection, transaction, scope.Tenant, [request.Court, request.Coach], ct))
            {
                await transaction.RollbackAsync(ct);
                return new(request.Id, PairStatus.OutsideFixture, false);
            }

            await InsertSnapshotAsync(connection, transaction, scope, request, ct);
            await InsertAllocationAsync(connection, transaction, scope, request, "court", request.Court, ct);
            insertedCourt = true;
            await InsertAllocationAsync(connection, transaction, scope, request, "coach", request.Coach, ct);
            if (beforeFixtureCommit is not null)
                await beforeFixtureCommit();
            await transaction.CommitAsync(ct);
            return new(request.Id, PairStatus.Confirmed, true);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ExclusionViolation &&
                                              error.ConstraintName == "race_no_overlap")
        {
            await transaction.RollbackAsync(ct);
            return new(request.Id, PairStatus.Busy, insertedCourt);
        }
    }

    internal static async Task<bool> LockResourcesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenant, Guid[] resourceIds, CancellationToken ct)
    {
        // Общий порядок по каноническим UUID, вне зависимости от порядка корта и тренера в заявке.
        await using var lockQuery = new NpgsqlCommand("""
            SELECT /* booking-race-resource-lock */ id
            FROM migo_catalog.resource
            WHERE tenant_id=@tenant AND id=ANY(@resources)
            ORDER BY id
            FOR NO KEY UPDATE
            """, connection, transaction);
        lockQuery.Parameters.AddWithValue("tenant", tenant);
        lockQuery.Parameters.AddWithValue("resources", resourceIds);
        var rows = 0;
        await using var locked = await lockQuery.ExecuteReaderAsync(ct);
        while (await locked.ReadAsync(ct))
            rows++;
        return rows == resourceIds.Length;
    }

    internal static async Task InsertSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FixtureScope scope, PairRequest request, CancellationToken ct,
        DateTimeOffset? expiresAt = null)
    {
        await using var command = new NpgsqlCommand("""
            WITH created AS (
                INSERT INTO booking_race.booking (tenant_id,id,current_snapshot,state,expires_at)
                VALUES (@tenant,@booking,1,@state,@expires) RETURNING tenant_id,id,current_snapshot
            )
            INSERT INTO booking_race.snapshot (tenant_id,booking_id,id,venue_id,court_id,coach_id,during)
            SELECT tenant_id,id,current_snapshot,@venue,@court,@coach,tstzrange(@lo,@hi,'[)') FROM created
            """, connection, transaction);
        AddCommonParameters(command, scope, request);
        command.Parameters.AddWithValue("court", request.Court);
        command.Parameters.AddWithValue("coach", request.Coach);
        command.Parameters.AddWithValue("state", expiresAt is null ? "confirmed" : "held");
        command.Parameters.AddWithValue("expires", NpgsqlTypes.NpgsqlDbType.TimestampTz, (object?)expiresAt ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new ProofFailure("Не создан точный снимок синтетической брони.");
    }

    internal static async Task InsertAllocationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, FixtureScope scope, PairRequest request,
        string kind, Guid resource, CancellationToken ct, string state = "confirmed", int version = 1)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO booking_race.allocation (tenant_id,booking_id,snapshot_id,venue_id,resource_id,kind,during,state)
            VALUES (@tenant,@booking,@snapshot,@venue,@resource,@kind,tstzrange(@lo,@hi,'[)'),@state)
            """, connection, transaction);
        AddCommonParameters(command, scope, request);
        command.Parameters.AddWithValue("resource", resource);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("snapshot", version);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new ProofFailure("Не создано синтетическое назначение ресурса.");
    }

    internal static async Task InsertNextSnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FixtureScope scope, PairRequest request, int version, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO booking_race.snapshot (tenant_id,booking_id,id,venue_id,court_id,coach_id,during)
            VALUES (@tenant,@booking,@snapshot,@venue,@court,@coach,tstzrange(@lo,@hi,'[)'))
            """, connection, transaction);
        AddCommonParameters(command, scope, request);
        command.Parameters.AddWithValue("snapshot", version);
        command.Parameters.AddWithValue("court", request.Court);
        command.Parameters.AddWithValue("coach", request.Coach);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new ProofFailure("Не создан новый неизменяемый снимок синтетической брони.");
    }

    private static void AddCommonParameters(NpgsqlCommand command, FixtureScope scope, PairRequest request)
    {
        command.Parameters.AddWithValue("tenant", scope.Tenant);
        command.Parameters.AddWithValue("venue", scope.Venue);
        command.Parameters.AddWithValue("booking", request.Id);
        command.Parameters.AddWithValue("lo", request.Start);
        command.Parameters.AddWithValue("hi", request.End);
    }
}
