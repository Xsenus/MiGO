using System.Globalization;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal enum PairChangeStatus { Moved, Cancelled, NotFound, StaleVersion, NotConfirmed, Busy, InvalidTarget, Deadline, CommitRejected }
internal readonly record struct ExpectedPair(int BookingId, int Version);
internal readonly record struct PairChange(PairChangeStatus Status, int? NewVersion = null, bool ReleasedPrior = false,
    bool InsertedCourt = false);

internal static class FixtureMoveWriter
{
    internal static Task<PairChange> MoveAsync(NpgsqlConnection connection, FixtureScope origin, FixtureScope destination,
        ExpectedPair expected, PairRequest target, TimeSpan budget, CancellationToken ct,
        Func<NpgsqlTransaction, CancellationToken, Task>? beforeFixtureCommit = null, TimeProvider? fixtureMonotonic = null) =>
        ExecuteAsync(connection, origin, destination, expected, target, budget, ct, beforeFixtureCommit,
            fixtureMonotonic ?? TimeProvider.System);

    internal static Task<PairChange> CancelAsync(NpgsqlConnection connection, FixtureScope scope, ExpectedPair expected,
        TimeSpan budget, CancellationToken ct) =>
        ExecuteAsync(connection, scope, scope, expected, null, budget, ct, null, TimeProvider.System);

    private static async Task<PairChange> ExecuteAsync(NpgsqlConnection connection, FixtureScope origin,
        FixtureScope destination, ExpectedPair expected, PairRequest? target, TimeSpan budget, CancellationToken ct,
        Func<NpgsqlTransaction, CancellationToken, Task>? beforeFixtureCommit, TimeProvider monotonic)
    {
        ct.ThrowIfCancellationRequested();
        if (origin.Tenant != destination.Tenant || target is { } move &&
            (move.Id != expected.BookingId || move.Start >= move.End || move.Court == move.Coach))
            return new(PairChangeStatus.InvalidTarget);
        if (expected.Version <= 0 || target is not null && expected.Version == int.MaxValue)
            return new(PairChangeStatus.StaleVersion);
        if (budget <= TimeSpan.Zero || budget > TimeSpan.FromSeconds(8))
            return new(PairChangeStatus.Deadline);

        var started = monotonic.GetTimestamp();
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(budget);
        var token = limited.Token;
        var released = false;
        var court = false;
        var committing = false;

        bool ReachedDeadline()
        {
            ct.ThrowIfCancellationRequested();
            // Таймер прерывает ожидание, но может сработать позже срока. Решение сверяем с монотонными часами.
            return monotonic.GetElapsedTime(started) >= budget || limited.IsCancellationRequested;
        }

        try
        {
            await using var tx = await connection.BeginTransactionAsync(token);
            if (ReachedDeadline())
                return new(PairChangeStatus.Deadline);
            await using (var limit = new NpgsqlCommand("SELECT set_config('lock_timeout', @budget, true)", connection, tx))
            {
                var ms = Math.Max(1, (int)Math.Ceiling((budget - monotonic.GetElapsedTime(started)).TotalMilliseconds));
                limit.Parameters.AddWithValue("budget", ms.ToString(CultureInfo.InvariantCulture) + "ms");
                await limit.ExecuteScalarAsync(token);
            }

            var before = await ReadAsync(connection, tx, origin, expected.BookingId, false, token);
            if (before is not { } previous)
                return new(PairChangeStatus.NotFound);
            if (previous.Version != expected.Version)
                return new(PairChangeStatus.StaleVersion);

            // Старые и новые UUID берём одной группой. Общий helper сортирует их в SQL.
            var required = target is { } candidate
                ? new[] { previous.Court, previous.Coach, candidate.Court, candidate.Coach }.Distinct().ToArray()
                : new[] { previous.Court, previous.Coach };
            if (!await FixtureBookingWriter.LockResourcesAsync(connection, tx, origin.Tenant, required, token))
                return new(PairChangeStatus.InvalidTarget);

            // После ожидания нельзя продолжать со старой парой: сначала актуальный корень под блокировкой.
            var current = await ReadAsync(connection, tx, origin, expected.BookingId, true, token);
            if (current is not { } actual)
                return new(PairChangeStatus.NotFound);
            if (actual.Version != expected.Version || actual.Court != previous.Court || actual.Coach != previous.Coach)
                return new(PairChangeStatus.StaleVersion);
            if (actual.State != "confirmed")
                return new(PairChangeStatus.NotConfirmed);

            if (ReachedDeadline())
                return new(PairChangeStatus.Deadline);
            await ReleasePriorAsync(connection, tx, origin, expected, token);
            released = true;
            var updatedVersion = expected.Version;
            if (target is { } replacement)
            {
                updatedVersion++;
                await FixtureBookingWriter.InsertNextSnapshotAsync(connection, tx, destination, replacement, updatedVersion, token);
                await FixtureBookingWriter.InsertAllocationAsync(connection, tx, destination, replacement, "court",
                    replacement.Court, token, version: updatedVersion);
                court = true;
                await FixtureBookingWriter.InsertAllocationAsync(connection, tx, destination, replacement, "coach",
                    replacement.Coach, token, version: updatedVersion);
            }

            await ChangeRootAsync(connection, tx, origin, expected, updatedVersion, target is null, token);
            if (beforeFixtureCommit is not null)
                await beforeFixtureCommit(tx, token);
            if (ReachedDeadline())
                return new(PairChangeStatus.Deadline, ReleasedPrior: released, InsertedCourt: court);
            committing = true;
            await tx.CommitAsync(token);
            return new(target is null ? PairChangeStatus.Cancelled : PairChangeStatus.Moved,
                updatedVersion, released, court);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ExclusionViolation &&
                                              error.ConstraintName == "race_no_overlap" && !committing)
        {
            return new(PairChangeStatus.Busy, ReleasedPrior: released, InsertedCourt: court);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation &&
                                              error.ConstraintName is "race_court_placement" or "race_coach_placement" &&
                                              !committing)
        {
            return new(PairChangeStatus.InvalidTarget, ReleasedPrior: released, InsertedCourt: court);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation && committing &&
            error.ConstraintName is "race_allocation_state" or "race_current_coach_state" or "race_current_court_state")
        {
            // Сервер явно отверг COMMIT. Не превращаем потерю соединения при COMMIT в гарантированный rollback.
            return new(PairChangeStatus.CommitRejected, ReleasedPrior: released, InsertedCourt: court);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.LockNotAvailable && !committing &&
                                               !ct.IsCancellationRequested)
        {
            return new(PairChangeStatus.Deadline, ReleasedPrior: released, InsertedCourt: court);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.QueryCanceled && !committing &&
                                               limited.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new(PairChangeStatus.Deadline, ReleasedPrior: released, InsertedCourt: court);
        }
        catch (OperationCanceledException) when (limited.IsCancellationRequested && !ct.IsCancellationRequested && !committing)
        {
            return new(PairChangeStatus.Deadline, ReleasedPrior: released, InsertedCourt: court);
        }
    }

    private static async Task<CurrentPair?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureScope scope, int bookingId, bool locked, CancellationToken ct)
    {
        var rowLock = locked ? "FOR NO KEY UPDATE OF b" : "";
        await using var command = new NpgsqlCommand($"""
            SELECT b.current_snapshot,b.state,s.court_id,s.coach_id
            FROM booking_race.booking b JOIN booking_race.snapshot s
              ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot)
            WHERE b.tenant_id=@tenant AND b.id=@booking AND s.venue_id=@venue
            {rowLock}
            """, connection, tx);
        command.Parameters.AddWithValue("tenant", scope.Tenant);
        command.Parameters.AddWithValue("booking", bookingId);
        command.Parameters.AddWithValue("venue", scope.Venue);
        await using var rows = await command.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) ? new(rows.GetInt32(0), rows.GetString(1), rows.GetGuid(2), rows.GetGuid(3)) : null;
    }

    private static async Task ReleasePriorAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureScope scope, ExpectedPair expected, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE booking_race.allocation SET state='released'
            WHERE tenant_id=@tenant AND booking_id=@booking AND snapshot_id=@version AND venue_id=@venue AND state='confirmed'
            """, connection, tx);
        AddIdentity(command, scope, expected);
        command.Parameters.AddWithValue("venue", scope.Venue);
        if (await command.ExecuteNonQueryAsync(ct) != 2)
            throw new ProofFailure("Освобождение допускается только для целой текущей пары.");
    }

    private static async Task ChangeRootAsync(NpgsqlConnection connection, NpgsqlTransaction tx, FixtureScope scope,
        ExpectedPair expected, int version, bool cancelled, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE booking_race.booking SET current_snapshot=@next,state=@state
            WHERE tenant_id=@tenant AND id=@booking AND current_snapshot=@version AND state='confirmed'
            """, connection, tx);
        AddIdentity(command, scope, expected);
        command.Parameters.AddWithValue("next", version);
        command.Parameters.AddWithValue("state", cancelled ? "cancelled" : "confirmed");
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new ProofFailure("Корневое состояние или версия неожиданно изменились.");
    }

    private static void AddIdentity(NpgsqlCommand command, FixtureScope scope, ExpectedPair expected)
    {
        command.Parameters.AddWithValue("tenant", scope.Tenant);
        command.Parameters.AddWithValue("booking", expected.BookingId);
        command.Parameters.AddWithValue("version", expected.Version);
    }

    private readonly record struct CurrentPair(int Version, string State, Guid Court, Guid Coach);
}
