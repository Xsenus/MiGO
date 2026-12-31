using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

internal static class ServiceHistoryWebProof
{
    internal static async Task CheckAsync(ServiceHistoryRead read, Guid booking,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, CancellationToken ct)
    {
        // Only this disposable process can bind a ticket to a pre-existing, verified D2 context.
        var actors = new[] { a, b, revoked };
        var proofs = actors.Select(_ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))).ToArray();
        await using var app = StandReceiptHost.CreateReceiptProofHost();
        app.MapPost("/_proof/history", async (HttpContext http) =>
        {
            var request = http.Request;
            var index = Array.IndexOf(proofs, request.Headers[StandReceiptHost.ProofHeader].ToString());
            if (index < 0 || request.QueryString.HasValue || request.ContentType != "application/json" ||
                request.ContentLength is not (> 0 and <= 192))
                return Results.NotFound();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
            try
            {
                using var body = await JsonDocument.ParseAsync(request.Body,
                    new JsonDocumentOptions { MaxDepth = 2 }, timeout.Token);
                var result = await read.FindAsync(actors[index], body.RootElement, timeout.Token);
                return result is null ? Results.BadRequest() : Results.Json(result);
            }
            catch (JsonException)
            {
                return Results.BadRequest();
            }
        });
        await app.StartAsync(ct);
        try
        {
            var api = StandReceiptHost.ReceiptProofAddress(app).Port;
            await RunWebAsync(JsonSerializer.Serialize(new { api, proofs, booking }), ct);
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
