using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

internal static class ServiceHistoryWebProof
{
    // The test server controls the interleaving. The browser has no publication endpoint.
    // Interleave with the final D2 check, first on the list and later on the receipt.
    private sealed class ReorderAtReply(PostgresServiceBookingHistory history,
        VerifiedVenueCalendarContext actor, Guid booking, Func<Task> publish) : IServiceHistoryAccess
    {
        private int phase;
        private int interrupted;

        public async ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext context, HistoryVenue[] candidates,
            CancellationToken ct)
        {
            var allowed = await history.AllowedAsync(context, candidates, ct);
            if (context == actor && allowed is { Length: 2 })
                Interlocked.CompareExchange(ref phase, 1, 0);
            return allowed;
        }

        public async ValueTask<ServiceHistoryLookup> LookupAsync(VerifiedVenueCalendarContext context,
            ServiceHistoryQuery query, CancellationToken ct)
        {
            var result = await history.LookupAsync(context, query, ct);
            if (context == actor && !result.Unavailable && result.Entry is { MinorUnits: 1100 } entry &&
                entry.Booking == booking)
            {
                if (query.Booking is null && Interlocked.Exchange(ref interrupted, 1) == 0)
                    return result with { Unavailable = true };
                if (query.Booking == booking) Interlocked.CompareExchange(ref phase, 3, 2);
            }
            return result;
        }

        internal async ValueTask<HistoryStaffSessions.Access> CheckAsync(HistoryStaffSessions.Assignment staff,
            CancellationToken ct)
        {
            var result = await history.CheckStaffAsync(staff, ct);
            if (staff.Actor != actor || result.Status != SessionVerification.Current) return result;
            // The first signal restores the original keys via two changes. The second
            // changes court numbers while the exact receipt is waiting for release.
            if (Interlocked.CompareExchange(ref phase, 2, 1) == 1 ||
                Interlocked.CompareExchange(ref phase, 4, 3) == 3)
                await publish();
            return result;
        }
    }

    internal static async Task CheckAsync(PostgresServiceBookingHistory history,
        Guid venue, Guid booking, Guid westBooking,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, CancellationToken ct) =>
        await HistoryOrderProcess.RunAsync((root, publish) =>
            CheckSharedAsync(history, venue, booking, westBooking, a, b, revoked, root, publish, ct), ct);

    private static async Task CheckSharedAsync(PostgresServiceBookingHistory history, Guid venue, Guid booking,
        Guid westBooking, VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, DirectoryInfo root, Func<Task> publish, CancellationToken ct)
    {
        var snapshot = await ServiceHistoryCatalogProof.CaptureAsync(history, a, b, revoked, booking, ct);
        if (snapshot.West.Booking != westBooking)
            throw new ProofFailure("West history returned a different booking than the original confirmation.");
        var interleaving = new ReorderAtReply(history, a, booking, publish);
        var directory = ServiceHistoryCatalogProof.Open(interleaving, root);
        var actors = new[] { a, b, revoked };
        var codes = actors.Select(_ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12))).ToArray();
        var assigned = actors.Select((actor, index) => new HistoryStaffSessions.Assignment(actor, venue,
            index == 1 ? "Администратор запада" : "Администратор площадок")).ToArray();
        var profiles = Enumerable.Range(0, actors.Length).ToDictionary(i => StaffCodeVerifier.Digest(codes[i]), i => assigned[i]);
        var sessions = new HistoryStaffSessions(TimeProvider.System, digest => profiles.GetValueOrDefault(digest),
            interleaving.CheckAsync);
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var app = StandReceiptHost.CreateReceiptProofHost();
        HistoryStaffHost.Map(app, key, sessions, directory, ct);
        await app.StartAsync(ct);
        try
        {
            var api = StandReceiptHost.ReceiptProofAddress(app).Port;
            await RunWebAsync(JsonSerializer.Serialize(new
            {
                api, key, codes, booking, westBooking, keys = snapshot.Keys, contexts = snapshot.Contexts,
                reorderedKey = snapshot.ReorderedKey
            }), ct);
            if (directory.Revision(a.Session.Scope.TenantId) != 4 || directory.Revision(b.Session.Scope.TenantId) != 1)
                throw new ProofFailure("D5 web did not refresh exactly one club.");
            var cold = ServiceHistoryCatalogProof.Open(history, root);
            var resumed = ServiceHistoryCatalogProof.Resume(history, root, directory);
            foreach (var fresh in new[] { cold, resumed })
                await ServiceHistoryCatalogProof.CheckPublishedAsync(fresh, snapshot, a, b, revoked, ct);
            var digest = resumed.BackupOrders(HistoryOrderProcess.BackupFile())
                ?? throw new ProofFailure("D5 did not save both published court orders.");
            // Only the trusted controller retains the accepted digest across processes.
            Console.WriteLine("D5 order backup: " + digest);
            Console.WriteLine(snapshot.Evidence);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    internal static async Task RunWebAsync(string input, CancellationToken ct, bool lessons = false, bool order = false)
    {
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = Path.GetFullPath("src/web"),
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(order ? "tests/lesson-order-stand.mjs" :
            lessons ? "tests/lesson-stand.mjs" : "tests/receipt-stand.mjs");
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        // Node on Windows needs SystemRoot to initialise before the script can run.
        if (OperatingSystem.IsWindows())
            start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.Environment["NODE_ENV"] = "production";
        start.Environment["NEXT_TELEMETRY_DISABLED"] = "1";
        using var child = Process.Start(start) ?? throw new ProofFailure("D5 web failed to launch.");
        string? failure = null;
        try
        {
            // Suppress framework diagnostics, never surface either child stream.
            var output = HasOneResultAsync(child.StandardOutput, order ? "D5_WEB_ORDER_OK" :
                lessons ? "D5_WEB_LESSONS_OK" : "D5_WEB_READ_OK", ct, value => failure = value);
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await child.StandardInput.WriteAsync(input.AsMemory(), ct);
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct);
            await errors;
            if (!await output || child.ExitCode != 0)
                throw new ProofFailure(order ? $"D5 web confirmation: {failure ?? "no checkpoint"}, exit {child.ExitCode}." :
                    lessons ? "D5 web lesson check failed." : "D5 web history did not pass.");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }

    // Framework startup lines vary with the platform. Only accept one exact probe marker.
    private static async Task<bool> HasOneResultAsync(StreamReader stream, string expected, CancellationToken ct,
        Action<string> failure)
    {
        int markers = 0;
        bool passed = false;
        while (await stream.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("D5_WEB_", StringComparison.Ordinal)) continue;
            if (line.Split(' ') is ["D5_WEB_ORDER_FAIL", var n, var http, var phase] &&
                int.TryParse(n, out var step) && step is >= 0 and <= 48 &&
                int.TryParse(http, out var status) && status is >= 0 and <= 599 && phase is "0" or "1")
                failure($"step {step}, HTTP {status}, status matched {phase}");
            markers++;
            passed = line == expected;
        }
        return passed && markers == 1;
    }
}
