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

        public async ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext context, HistoryVenue[] candidates,
            CancellationToken ct)
        {
            var allowed = await history.AllowedAsync(context, candidates, ct);
            if (context == actor && allowed is { Length: 2 })
                Interlocked.CompareExchange(ref phase, 1, 0);
            return allowed;
        }

        public async ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext context,
            ServiceHistoryQuery query, CancellationToken ct)
        {
            var entry = await history.FindAsync(context, query, ct);
            if (context == actor && query.Booking == booking && entry?.Booking == booking && entry.MinorUnits == 1100)
                Interlocked.CompareExchange(ref phase, 3, 2);
            return entry;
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
            {
                if (fresh.Revision(a.Session.Scope.TenantId) != 4 || fresh.Revision(b.Session.Scope.TenantId) != 1 ||
                    await fresh.ListAsync(a, ct) is not [var berlin, var east] || berlin.Key != snapshot.ReorderedKey ||
                    east != snapshot.Sites[1] || await fresh.ListAsync(b, ct) is not [var west] || west.Key != snapshot.Keys[2] ||
                    await ServiceHistoryCatalogProof.CheckWestAsync(fresh, b, west.Key, ct) != snapshot.West ||
                    (await fresh.FindAsync(a, berlin.Key, snapshot.ByNumber, ct))?.Receipt !=
                        (snapshot.Original.Receipt! with { Court = 2 }) ||
                    await fresh.FindAsync(a, snapshot.Keys[0], snapshot.ByNumber, ct) is not { Receipt: null })
                    throw new ProofFailure("D5 reopened desk lost the published order or a receipt.");
            }
            Console.WriteLine(snapshot.Evidence);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    private static async Task RunWebAsync(string input, CancellationToken ct)
    {
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = Path.GetFullPath("src/web"),
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add("tests/receipt-stand.mjs");
        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        start.Environment["NODE_ENV"] = "production";
        start.Environment["NEXT_TELEMETRY_DISABLED"] = "1";
        using var child = Process.Start(start) ?? throw new ProofFailure("D5 web failed to launch.");
        try
        {
            // Suppress framework diagnostics, never surface either child stream.
            var output = HasOneResultAsync(child.StandardOutput, ct);
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await child.StandardInput.WriteAsync(input.AsMemory(), ct);
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct);
            await errors;
            if (!await output || child.ExitCode != 0)
                throw new ProofFailure("D5 web history did not pass.");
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
    private static async Task<bool> HasOneResultAsync(StreamReader stream, CancellationToken ct)
    {
        int markers = 0;
        bool passed = false;
        while (await stream.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("D5_WEB_", StringComparison.Ordinal)) continue;
            markers++;
            passed = line == "D5_WEB_READ_OK";
        }
        return passed && markers == 1;
    }
}
