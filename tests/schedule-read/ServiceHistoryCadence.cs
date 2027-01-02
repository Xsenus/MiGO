using System.Diagnostics;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class ServiceHistoryProfile
{
    // One monotonic schedule per pair of callers. A late start does not move the
    // following deadlines. Keep a single outstanding read per club, including backlog.
    private readonly record struct Window(long Begin, long End);
    private sealed record Desk(VerifiedVenueCalendarContext Staff, Guid Site, JsonElement Request,
        ServiceHistoryRead.Summary Expected, int Count, int PeriodUs);

    private sealed record Mode(ServiceHistoryDirectory Directory, bool Prepared);

    private static async Task<string> PacedReadsAsync(PostgresServiceBookingHistory history,
        PostgresServiceBookingHistory control,
        VerifiedVenueCalendarContext other, ServiceHistoryEntry a, ServiceHistoryEntry b,
        NpgsqlDataSource writer, int pid, int otherPid, string run, CancellationToken ct)
    {
        var paced = new Mode(ServiceHistoryCatalogProof.Open(history), true);
        var plain = new Mode(ServiceHistoryCatalogProof.Open(control), false);
        var directory = paced.Directory;
        if (await directory.ListAsync(other, ct) is not [{ Name: "Берлин" } berlin, _] ||
            await directory.ListAsync(Actor, ct) is not [{ Name: "Запад" } west] || west.Key == berlin.Key ||
            await plain.Directory.ListAsync(other, ct) is not [{ Name: "Берлин" } site, _] || site.Key != berlin.Key ||
            await plain.Directory.ListAsync(Actor, ct) is not [{ Name: "Запад" } home] || home.Key != west.Key)
            throw new ProofFailure("paced directory");
        var left = new Desk(other, berlin.Key, Local("2044-01-15T09:05:00.000000+01:00"),
            new(a.Booking, 1, true, "2044-01-15T09:05:00.000000+01:00", "2044-01-15T09:50:00.000000+01:00",
                "Europe/Berlin", "XXX", "1100"), 100, 10_000);
        var right = new Desk(Actor, west.Key, Local("2044-01-15T14:05:00.000000+00:00"),
            new(b.Booking, 1, true, "2044-01-15T14:05:00.000000+00:00", "2044-01-15T14:50:00.000000+00:00",
                "UTC", "XXX", "1800"), 200, 5_000);
        static JsonElement Local(string start) => JsonSerializer.SerializeToElement(new object[] { 1, start });

        async Task DenyOtherAsync(ServiceHistoryDirectory source, Desk own, Desk foreign)
        {
            var number = JsonSerializer.SerializeToElement(new[] { foreign.Expected.Booking });
            if (await source.FindAsync(own.Staff, own.Site, number, ct) is not { Receipt: null, Unavailable: false } ||
                await source.FindAsync(own.Staff, foreign.Site, foreign.Request, ct) is not { Receipt: null, Unavailable: false })
                throw new ProofFailure("paced isolation");
        }

        foreach (var mode in new[] { paced, plain })
        {
            await DenyOtherAsync(mode.Directory, left, right);
            await DenyOtherAsync(mode.Directory, right, left);
            // Hold one checkout so both clubs must use the same physical connector.
            // Four time searches, one by number. Do not retain a result between calls.
            await using (var held = await writer.OpenConnectionAsync(ct))
            {
                var available = held.ProcessID == pid ? otherPid : pid;
                var initial = await PoolUsesAsync(writer, available, ct);
                await ReadAsync(mode, left);
                await ReadAsync(mode, right);
                await ReadAsync(mode, left with { Request = JsonSerializer.SerializeToElement(new[] { a.Booking }) });
                await ReadAsync(mode, right);
                await ReadAsync(mode, left);
                var final = await PoolUsesAsync(writer, available, ct);
                if (final.Candidate.Total - initial.Candidate.Total != (mode.Prepared ? 4 : 0) ||
                    final.Permission.Total - initial.Permission.Total != 10 ||
                    final.Recorder.Total - initial.Recorder.Total != 5 ||
                    await EffectiveAvailabilityD5Proof.CleanAsync(writer, run, ct) != available)
                    throw new ProofFailure("paced connector reuse");
            }
            for (int i = 0; i < 5; i++)
                await Task.WhenAll(ReadAsync(mode, left), ReadAsync(mode, right));
        }

        var before = await TotalsAsync();
        var reports = new List<string>();
        for (int round = 1; round <= 3; round++)
        {
            foreach (var busy in new[] { round == 2, round != 2 })
            {
                // Pair equal offered loads back to back. Reverse the order for the middle round
                // and for the busy arm, so each implementation goes first three times.
                bool preparedFirst = (round != 2) != busy;
                foreach (var mode in preparedFirst ? new[] { paced, plain } : new[] { plain, paced })
                {
                    var origin = Stopwatch.GetTimestamp();
                    var quiet = SeriesAsync(mode, left, origin);
                    var busyReads = busy ? SeriesAsync(mode, right, origin) : Task.FromResult(Array.Empty<Window>());
                    await Task.WhenAll(quiet, busyReads);
                    var x = await quiet;
                    var y = await busyReads;
                    int overlap = CountOverlap(x, y);
                    if (busy && overlap == 0) throw new ProofFailure("missing paced overlap");
                    var after = await TotalsAsync();
                    var reads = left.Count + (busy ? right.Count : 0);
                    if (after.Permission - before.Permission != reads * 2 || after.Recorder - before.Recorder != reads ||
                        after.Candidate - before.Candidate != (mode.Prepared ? reads : 0))
                        throw new ProofFailure("paced guards");
                    before = after;
                    var label = mode.Prepared ? "paced" : "plain";
                    reports.Add($"{label} {round} {(busy ? 1 : 0)} {x.Length} {y.Length} {overlap} " +
                        $"{Distribution(x, left.PeriodUs)} {Distribution(y, right.PeriodUs)}");
                }
            }
        }
        foreach (var mode in new[] { plain, paced })
        {
            await DenyOtherAsync(mode.Directory, right, left);
            await DenyOtherAsync(mode.Directory, left, right);
        }
        await TotalsAsync();
        return string.Join("\n", reports);

        async Task ReadAsync(Mode mode, Desk desk)
        {
            var reply = await mode.Directory.FindAsync(desk.Staff, desk.Site, desk.Request, ct);
            if (reply is not { Unavailable: false } || reply.Receipt != desk.Expected)
                throw new ProofFailure("paced receipt");
        }

        async Task<Window[]> SeriesAsync(Mode mode, Desk desk, long origin)
        {
            long Now() => Stopwatch.GetElapsedTime(origin).Ticks / 10;
            var samples = new Window[desk.Count];
            for (int i = 0; i < samples.Length; i++)
            {
                var due = (long)i * desk.PeriodUs;
                long remaining;
                while ((remaining = due - Now()) > 0)
                    await Task.Delay((int)((remaining + 999) / 1000), ct);
                var begin = Now();
                await ReadAsync(mode, desk);
                samples[i] = new(begin, Now());
            }
            return samples;
        }

        async Task<(long Permission, long Recorder, long Candidate)> TotalsAsync()
        {
            await using var first = await writer.OpenConnectionAsync(ct);
            await using var second = await writer.OpenConnectionAsync(ct);
            var p = await EffectiveAvailabilityD5Proof.CleanAsync(first, run, ct);
            var q = await EffectiveAvailabilityD5Proof.CleanAsync(second, run, ct);
            if (!((p == pid && q == otherPid) || (p == otherPid && q == pid)) || pid == otherPid)
                throw new ProofFailure("paced backend");
            var one = await HistoryUsesAsync(first, ct);
            var two = await HistoryUsesAsync(second, ct);
            return (one.Permission.Total + two.Permission.Total, one.Recorder.Total + two.Recorder.Total,
                one.Candidate.Total + two.Candidate.Total);
        }
    }

    private static int CountOverlap(Window[] a, Window[] b) =>
        a.Count(x => b.Any(y => x.Begin < y.End && y.Begin < x.End));

    private static bool CheckCadence()
    {
        // A late request stays in the percentile and the next deadline does not drift.
        var samples = Enumerable.Range(0, 100).Select(i => new Window(i * 1000, i * 1000 + i + 1)).ToArray();
        samples[^2] = new(98_000, 100_000);
        samples[^1] = new(100_000, 100_100);
        return Distribution(samples, 1000) == "1 50/95/100 0/0/0 50/95/1100" &&
            CountOverlap([new(0, 10), new(11, 20)], [new(10, 11), new(14, 17), new(18, 19)]) == 1;
    }

    private static string Distribution(Window[] samples, int period)
    {
        if (samples.Length == 0) return "0 0/0/0 0/0/0 0/0/0";
        long[] service = new long[samples.Length], delay = new long[samples.Length], total = new long[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            var due = (long)i * period;
            var sample = samples[i];
            if (sample.Begin < due || sample.End <= sample.Begin || (i > 0 && sample.Begin < samples[i - 1].End))
                throw new ProofFailure("paced timestamps");
            service[i] = sample.End - sample.Begin;
            delay[i] = sample.Begin - due;
            total[i] = sample.End - due;
        }
        return $"{delay.Count(x => x >= period)} {Triple(service)} {Triple(delay)} {Triple(total)}";

        static string Triple(long[] values)
        {
            Array.Sort(values);
            int n = values.Length;
            return $"{values[n / 2 - 1]}/{values[n * 95 / 100 - 1]}/{values[n * 99 / 100 - 1]}";
        }
    }
}
