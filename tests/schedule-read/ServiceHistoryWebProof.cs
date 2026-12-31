using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

internal static class ServiceHistoryWebProof
{
    internal static async Task CheckAsync(ServiceHistoryDirectory directory, PostgresServiceBookingHistory history,
        Guid venue, Guid booking,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, CancellationToken ct)
    {
        var own = await directory.ListAsync(a, ct);
        var other = await directory.ListAsync(b, ct);
        if (own is not [{ Name: "Берлин", Zone: "Europe/Berlin", Courts: 1 },
                { Name: "Новосибирск", Zone: "Asia/Novosibirsk", Courts: 1 }] ||
            other is not [{ Name: "Запад", Zone: "UTC", Courts: 1 }] ||
            await directory.ListAsync(revoked, ct) is not { Length: 0 } ||
            await directory.ListAsync(a with { RegisteredPublicId = b.RegisteredPublicId }, ct) is not { Length: 0 })
            throw new ProofFailure("Incorrect D2 history directory.");
        var keys = new[] { own[0].Key, own[1].Key, other[0].Key };
        if (keys.Contains(Guid.Empty) || keys.Distinct().Count() != 3)
            throw new ProofFailure("Shared venue selection across assignments.");
        var actors = new[] { a, b, revoked };
        var codes = actors.Select(_ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12))).ToArray();
        var assigned = actors.Select((actor, index) => new HistoryStaffSessions.Assignment(actor, venue,
            index == 1 ? "Администратор запада" : "Администратор площадок")).ToArray();
        var profiles = Enumerable.Range(0, actors.Length).ToDictionary(i => StaffCodeVerifier.Digest(codes[i]), i => assigned[i]);
        var sessions = new HistoryStaffSessions(TimeProvider.System, digest => profiles.GetValueOrDefault(digest),
            history.CheckStaffAsync);
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var app = StandReceiptHost.CreateReceiptProofHost();
        HistoryStaffHost.Map(app, key, sessions, directory, ct);
        await app.StartAsync(ct);
        try
        {
            var api = StandReceiptHost.ReceiptProofAddress(app).Port;
            await RunWebAsync(JsonSerializer.Serialize(new { api, key, codes, booking, keys }), ct);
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
