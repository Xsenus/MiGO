using System.Diagnostics.Metrics;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class ServiceHistoryProfile
{
    // One writer connection holds B's rollback-only history. Every A request rents the
    // other slot of the same pool, including when B is idle. No new database principal.
    private static async Task<string> ParallelReadsAsync(PostgresServiceBookingHistory history,
        VerifiedVenueCalendarContext other, ServiceHistoryEntry a, ServiceHistoryEntry b,
        NpgsqlConnection c, NpgsqlTransaction tx, BookingSelection scope, Item[] rows,
        NpgsqlDataSource writer, int otherPid, CancellationToken ct)
    {
        var timeA = ServiceBookingHistoryProof.Time;
        var timeB = ServiceBookingHistoryProof.WestTime;
        var foreign = new BookingSelection(new(other.Session.Scope.TenantId, RoleScopeKind.Venue, Venue), Subject);
        if (a.Booking == b.Booking || a.Court != Court || b.Court != Court || a.Venue != Venue || b.Venue != Venue ||
            other.Session.Scope.AccountId != Subject || foreign.Scope.TenantId == Tenant)
            throw new ProofFailure("fixture scopes");

        // Deliberately request the real, committed price from A on the connection bound to B.
        // Check the raw row count, so even a row later rejected by the decoder fails this test.
        foreach (var query in new[] { timeA, new ServiceHistoryQuery(Venue, a.Booking, null, null) })
        {
            await using var q = PostgresServiceBookingHistory.Candidates(c, tx, foreign, query);
            if (!query.Booking.HasValue) await q.PrepareAsync(ct);
            await using var reader = await q.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) throw new ProofFailure("cross-tenant SQL");
        }
        var mismatched = other with { Session = other.Session with { SessionId = Actor.Session.SessionId } };
        if (await history.FindAsync(other, new(Venue, b.Booking, null, null), ct) is not null ||
            await history.FindAsync(other, timeB, ct) is not null ||
            await history.FindAsync(other, timeA with { Venue = Id(2, 2) }, ct) is not null ||
            await history.FindAsync(mismatched, timeA, ct) is not null ||
            await history.FindAsync(other, new(Venue, a.Booking, null, null), ct) != a)
            throw new ProofFailure("cross-tenant history");

        for (int i = 0; i < 6; i++)
            await ReadAAsync();
        var before = await PoolUsesAsync(writer, otherPid, ct);
        var reports = new List<string>();
        for (int round = 1; round <= 3; round++)
        {
            // Alternate order. Each measurement has exactly one caller in A and zero or one in B.
            foreach (var busy in new[] { round == 2, round != 2 })
            {
                using var capture = new ReadMetrics();
                var quiet = BatchAsync();
                var background = busy ? LoadAsync(quiet, round) : Task.FromResult(0);
                await Task.WhenAll(quiet, background);
                var count = await background;
                if (busy && count == 0) throw new ProofFailure("no overlap");
                reports.Add(capture.Report(round, busy, count));
            }
        }
        // All 600 application searches must read live access both before and after the
        // document. Then try a revoked session on that very backend and recover with A.
        var after = await PoolUsesAsync(writer, otherPid, ct);
        if (after.Permission.Total - before.Permission.Total != 1200 ||
            after.Candidate.Total - before.Candidate.Total != 600 ||
            after.Recorder.Total - before.Recorder.Total != 600)
            throw new ProofFailure("missing revalidation");
        var revoked = other with { Session = other.Session with { SessionId = BookingAvailabilityReadProof.RevokedLookup } };
        if (await history.FindAsync(revoked, timeA, ct) is not null) throw new ProofFailure("revoked session");
        await ReadAAsync();
        var recovered = await PoolUsesAsync(writer, otherPid, ct);
        if (recovered.Permission.Total - after.Permission.Total != 3 ||
            recovered.Candidate.Total - after.Candidate.Total != 1 ||
            recovered.Recorder.Total - after.Recorder.Total != 1)
            throw new ProofFailure("permission reuse after revocation");
        return string.Join("\n", reports);

        async Task ReadAAsync()
        {
            var result = await history.FindAsync(other, timeA, ct);
            if (result != a || !result.Start.EqualsExact(a.Start) || !result.End.EqualsExact(a.End))
                throw new ProofFailure("quiet result");
        }

        async Task BatchAsync()
        {
            for (int i = 0; i < 100; i++)
                await ReadAAsync();
        }

        async Task<int> LoadAsync(Task quiet, int round)
        {
            int completed = 0;
            while (!quiet.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                var row = rows[(completed * 73 + round * 101) % Size];
                await using var cmd = PostgresServiceBookingHistory.Candidates(c, tx, scope, row.Time);
                // Keep the continuous background load on the original unprepared path.
                cmd.CommandText = "/* unprepared */ " + cmd.CommandText;
                var result = await InspectAsync(cmd, row.Time, ct);
                if (result is not { Zone: "UTC", Currency: "XXX", MinorUnits: 1200 } ||
                    result.Booking != row.Booking || !row.Time.Matches(result) ||
                    !result.End.EqualsExact(row.Start.AddHours(1)))
                    throw new ProofFailure("busy result");
                // Do not count the last operation if it finished after the quiet caller.
                if (!quiet.IsCompleted) completed++;
            }
            return completed;
        }
    }

    private static async Task<ServiceHistoryEntry?> InspectAsync(NpgsqlCommand cmd, ServiceHistoryQuery query,
        CancellationToken ct) => (await ReadMatchAsync(cmd, query, ct)).Result;

    private static async Task<ServiceHistoryMatch> ReadMatchAsync(NpgsqlCommand cmd, ServiceHistoryQuery query,
        CancellationToken ct)
    {
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var match = new ServiceHistoryMatch(Actor, query);
        while (await r.ReadAsync(ct))
            if (!match.Inspect(r.GetGuid(0), r.GetString(1), r.GetFieldValue<byte[]>(2), r.GetString(3), r.GetString(4)))
                throw new ProofFailure("document");
        return match;
    }

    // Only A uses FindAsync during sampling. B runs the candidate command directly in the
    // transaction that owns its generated data. Never forward tags, plans or individual samples.
    private sealed class ReadMetrics : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly List<long>[] samples = [[], [], [], [], [], [], []];
        private bool invalid;

        internal ReadMetrics()
        {
            listener.InstrumentPublished = (instrument, target) =>
            {
                if (instrument.Meter.Name == ServiceHistoryMetrics.Name)
                    target.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<double>((instrument, seconds, tags, _) =>
            {
                var index = instrument.Name switch
                {
                    "migo.booking.history.duration" => 0,
                    "migo.booking.history.connection.duration" => 1,
                    "migo.booking.history.tenant_entry.duration" => 2,
                    "migo.booking.history.candidates.duration" => 3,
                    "migo.booking.history.route.duration" => 4,
                    "migo.booking.history.permission.duration" => 5,
                    "migo.booking.history.recorder.duration" => 6,
                    _ => -1
                };
                if (index < 0 || !tags.IsEmpty || instrument.Unit != "s" ||
                    !double.IsFinite(seconds) || seconds < 0 || seconds > 35)
                    invalid = true;
                else
                    samples[index].Add((long)Math.Ceiling(seconds * 1_000_000));
            });
            listener.Start();
        }

        internal string Report(int round, bool busy, int completed)
        {
            if (invalid || samples.Any(x => x.Count != 100))
                throw new ProofFailure("metric samples");
            for (int i = 0; i < 100; i++)
                // Every phase is rounded up separately to a whole microsecond.
                if (samples[0][i] == 0 || samples.Skip(1).Sum(s => s[i]) > samples[0][i] + samples.Length - 1)
                    throw new ProofFailure("metric boundaries");
            return $"{round} {(busy ? 1 : 0)} 100 {completed} " + string.Join(" ", samples.Select(Triple));

            static string Triple(List<long> times)
            {
                times.Sort();
                return $"{times[49]}/{times[94]}/{times[98]}";
            }
        }

        public void Dispose() => listener.Dispose();
    }
}
