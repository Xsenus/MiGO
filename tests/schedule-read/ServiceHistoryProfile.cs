using System.Diagnostics;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class ServiceHistoryProfile
{
    // Frozen time predicate and projection from 7e1b8fe. Never selectable by the application.
    private const string Previous = """
            SELECT r.booking_id,r.command_key,r.fingerprint,p.checksum,p.payload
            FROM migo_d4_confirm.receipt r
            JOIN migo_d5_availability.service_price p
              USING (tenant_id,venue_id,principal_id,booking_id,snapshot_id)
            WHERE r.tenant_id=@tenant AND r.venue_id=@venue AND r.principal_id=@subject
              AND r.operation='confirm_booking' AND pg_catalog.current_setting('transaction_read_only')='on' AND (
                SELECT pg_catalog.bool_and(s.during @> @instant)
                FROM migo_booking.snapshot_requirement s
                WHERE (s.tenant_id,s.venue_id,s.booking_id,s.snapshot_id) =
                      (r.tenant_id,r.venue_id,r.booking_id,r.snapshot_id)) LIMIT @limit
            """;

    internal static async Task<int> RunAsync(string path)
    {
        if (StandSocket.Find(path) is not { } socket || !Console.IsInputRedirected)
            return 2;
        var first = await Console.In.ReadLineAsync();
        var second = await Console.In.ReadLineAsync();
        if (!StandSocket.IsPassword(first) || !StandSocket.IsPassword(second) || first == second ||
            await Console.In.ReadLineAsync() is not null)
            return 2;
        var stage = 10;
        var stats = new Diagnostics();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = timeout.Token;
            var rows = await PrepareAsync(ct);
            stage = 11;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", first!);
            await using var writer = PersistentBookingMoveProof.Source(socket, "migo_d4_writer", second!,
                proveNoReset: true, maxPool: 2);
            var pid = await EffectiveAvailabilityD5Proof.CleanAsync(writer, socket.Run, ct);
            var history = new PostgresServiceBookingHistory(resolver, writer);
            var other = new VerifiedVenueCalendarContext("fixture-a", new(Id(5, 6), new(Id(1, 1), Subject)));
            var a = await history.FindAsync(other, ServiceBookingHistoryProof.Time, ct);
            var b = await history.FindAsync(Actor, ServiceBookingHistoryProof.WestTime, ct);
            if (a is not { MinorUnits: 1100 } || b is not { MinorUnits: 1800 } ||
                !await PostgresVenueAuthority.MatchesRouteAsync(resolver, Actor, ct))
                return stage;
            string result, parallel, permission, recorder, candidate;
            long waitMs;
            int otherPid;
            stage = 12;
            await using (var c = await writer.OpenConnectionAsync(ct))
            {
                var session = Actor.Session;
                var scope = new BookingSelection(new(Tenant, RoleScopeKind.Venue, Venue), Subject);
                await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
                var tx = attempt.Transaction;
                if (c.ProcessID != pid || !await ConfirmationAccess.EnterTenantAsync(c, attempt, session.Scope, ct) ||
                    await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) is not { } authority ||
                    !await ConfirmationAccess.BindVenueAsync(c, tx, Venue, ct) || !await ConfirmationProfile.EffectsReadyAsync(c, tx, ct))
                    return stage;
                stage = 13;
                await InsertAsync(c, tx, rows, ct);
                stage = 14;
                await using (var guard = new NpgsqlCommand("SET CONSTRAINTS ALL IMMEDIATE; SET TRANSACTION READ ONLY", c, tx))
                    await guard.ExecuteNonQueryAsync(ct);
                stage = 15;
                stats.SetupMs = stats.Elapsed.ElapsedMilliseconds;
                result = await CompareAsync(c, tx, scope, rows, stats, ct);
                stage = 21;
                permission = await PermissionProfileAsync(c, tx, scope, authority, ct);
                stage = 22;
                recorder = await RecorderProfileAsync(c, tx, scope, authority, rows[0], ct);
                stage = 25;
                candidate = await CandidateProfileAsync(c, tx, scope, rows, ct);
                stage = 20;
                otherPid = await EffectiveAvailabilityD5Proof.CleanAsync(writer, socket.Run, ct);
                if (otherPid == pid) return stage;
                parallel = await ParallelReadsAsync(history, other, a, b, c, tx, scope, rows, writer, otherPid, ct);
                // B still holds its own tenant lock. Observe the actual wait on the other
                // connection and let the reader's existing 2500 ms lock timeout expire.
                stage = 23;
                var previous = await PoolUsesAsync(writer, otherPid, ct);
                var start = Stopwatch.GetTimestamp();
                var pending = history.LookupAsync(Actor, ServiceBookingHistoryProof.WestTime, ct).AsTask();
                await Task.WhenAll(pending, EffectiveAvailabilityD5Proof.ObserveTenantWaitAsync(
                    c, otherPid, pid, pending, ct));
                waitMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (await pending is not { Unavailable: true, Entry: null } || waitMs < 2000 ||
                    await EffectiveAvailabilityD5Proof.CleanAsync(writer, socket.Run, ct) != otherPid ||
                    await PoolUsesAsync(writer, otherPid, ct) != previous ||
                    await history.LookupAsync(other, ServiceBookingHistoryProof.Time, ct) != new ServiceHistoryLookup(a))
                    return stage;
                stage = 16;
                if (await EffectiveAvailabilityD5Proof.CleanAsync(writer, socket.Run, ct) != otherPid ||
                    await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                    return stage;
                await tx.RollbackAsync(ct);
            }
            stage = 17;
            // Hold one checkout while inspecting the other. The pool may return either PID first.
            await using (var held = await writer.OpenConnectionAsync(ct))
            {
                var left = await EffectiveAvailabilityD5Proof.CleanAsync(held, socket.Run, ct);
                var right = await EffectiveAvailabilityD5Proof.CleanAsync(writer, socket.Run, ct);
                if (!((left == pid && right == otherPid) || (left == otherPid && right == pid))) return stage;
            }
            if (await history.FindAsync(Actor, rows[^1].Number, ct) is not null ||
                await history.FindAsync(Actor, rows[0].Time, ct) is not null ||
                await history.FindAsync(other, ServiceBookingHistoryProof.Time, ct) != a ||
                await history.FindAsync(Actor, ServiceBookingHistoryProof.WestTime, ct) != b)
                return stage;
            stage = 24;
            var control = new PostgresServiceBookingHistory(resolver, writer) { UnpreparedTimeControl = true };
            var paced = await PacedReadsAsync(history, control, other, a, b, writer, pid, otherPid, socket.Run, ct);
            stage = 17;
            Console.WriteLine(stats.Report(stage));
            Console.WriteLine(result);
            Console.WriteLine(parallel);
            Console.WriteLine("permission " + permission);
            Console.WriteLine("recorder " + recorder);
            Console.WriteLine("wait " + waitMs);
            Console.WriteLine(paced);
            Console.WriteLine("candidate " + candidate);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine(stats.Report(stage));
            return 18;
        }
        catch (HistoryJoinExceeded) { return 19; }
        catch (Exception) { return stage; } // No generated documents, commands, plans or login data in the logs.
    }

    private sealed class HistoryJoinExceeded : Exception { }

    // Keep a bounded, numeric explanation even if the run hits the shared deadline.
    private sealed class Diagnostics
    {
        internal readonly Stopwatch Elapsed = Stopwatch.StartNew();
        internal long SetupMs;
        internal int Pairs;
        internal Sample Baseline, Current;
        internal string Report(int stage) =>
            $"{stage} {SetupMs} {Elapsed.ElapsedMilliseconds} {Pairs} {Baseline.Details} {Current.Details}";
    }

    private readonly record struct Sample(int Micros, int Estimate, long Blocks, int Planning, long Loops, long Removed)
    {
        internal string Details => $"{Planning} {Micros} {Blocks} {Loops} {Removed}";
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("Plans", out var plans))
            foreach (var child in plans.EnumerateArray())
                foreach (var nested in Nodes(child))
                    yield return nested;
    }

    private static async Task<string> CompareAsync(NpgsqlConnection c, NpgsqlTransaction tx, BookingSelection scope,
        Item[] rows, Diagnostics stats, CancellationToken ct)
    {
        NpgsqlCommand Command(ServiceHistoryQuery query, bool previous)
        {
            var cmd = PostgresServiceBookingHistory.Candidates(c, tx, scope, query);
            if (previous) cmd.CommandText = Previous;
            return cmd;
        }

        async Task<Sample> MeasureAsync(ServiceHistoryQuery query, bool previous)
        {
            await using var cmd = Command(query, previous);
            cmd.CommandText = "EXPLAIN (ANALYZE, BUFFERS, SETTINGS, TIMING OFF, FORMAT JSON) " + cmd.CommandText;
            using var json = JsonDocument.Parse((string)(await cmd.ExecuteScalarAsync(ct) ?? throw new ProofFailure("plan")));
            var report = json.RootElement[0];
            var plan = report.GetProperty("Plan");
            if (plan.GetProperty("Node Type").GetString() != "Limit" || plan.GetProperty("Actual Rows").GetDouble() != 1 ||
                plan.GetProperty("Temp Written Blocks").GetInt64() != 0 || plan.GetProperty("Temp Read Blocks").GetInt64() != 0)
                throw new ProofFailure("shape");
            var nodes = Nodes(plan).ToArray();
            var sample = new Sample((int)Math.Ceiling(report.GetProperty("Execution Time").GetDecimal() * 1000),
                plan.GetProperty("Plan Rows").GetInt32(),
                plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64(),
                (int)Math.Ceiling(report.GetProperty("Planning Time").GetDecimal() * 1000),
                nodes.Max(n => (long)n.GetProperty("Actual Loops").GetDouble()),
                nodes.Max(n => n.TryGetProperty("Rows Removed by Join Filter", out var removed)
                    ? (long)(removed.GetDouble() * n.GetProperty("Actual Loops").GetDouble()) : 0));
            // Only one snapshot covers each tested instant. Allow linear work, but reject
            // the 526850 pairwise rejects seen before the lookup was bound to that snapshot.
            if (!previous && sample.Removed > 4L * Size)
                throw new HistoryJoinExceeded();
            return sample;
        }

        async Task<ServiceHistoryEntry?> FindAsync(ServiceHistoryQuery query, bool previous)
        {
            await using var cmd = Command(query, previous);
            return await InspectAsync(cmd, query, ct);
        }

        var current = stats.Current = await MeasureAsync(rows[^1].Time, false);
        var baseline = stats.Baseline = await MeasureAsync(rows[^1].Time, true);
        foreach (var item in new[] { rows[0], rows[Size / 2], rows[^1] })
        {
            var exact = await FindAsync(item.Number, false);
            if (exact is not { MinorUnits: 1200 } || exact.Booking != item.Booking || !item.Time.Matches(exact) ||
                await FindAsync(item.Time, false) != exact || await FindAsync(item.Time, true) != exact)
                throw new ProofFailure("equivalence");
        }
        foreach (var miss in new[] { First.AddTicks(-10), First.AddHours(Size) })
        {
            var absent = rows[0].Time with { Start = miss };
            if (await FindAsync(absent, false) is not null || await FindAsync(absent, true) is not null)
                throw new ProofFailure("boundary");
        }

        var before = new List<string> { $"{baseline.Micros} {baseline.Estimate} {baseline.Blocks}" };
        var after = new List<string> { $"{current.Micros} {current.Estimate} {current.Blocks}" };
        for (int round = 0; round < 3; round++)
        {
            var old = new Sample[100];
            var next = new Sample[100];
            for (int i = 0; i < old.Length; i++)
            {
                // Spread hits across the same history and alternate which query goes first.
                var time = rows[(i * 73 + round * 101) % Size].Time;
                var previous = (i + round) % 2 == 0;
                (previous ? old : next)[i] = await MeasureAsync(time, previous);
                (previous ? next : old)[i] = await MeasureAsync(time, !previous);
                stats.Pairs++;
            }
            before.Add(Summarize(old));
            after.Add(Summarize(next));
        }
        return string.Join(" ", before) + "\n" + string.Join(" ", after);
    }

    private static string Summarize(Sample[] values)
    {
        var times = values.Select(x => x.Micros).Order().ToArray();
        return $"{times[49]}/{times[94]}/{times[98]}/{values.Max(x => x.Blocks)}";
    }
}
