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
    internal static async Task CheckAsync(ServiceHistoryDirectory directory, Guid booking,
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
                var selection = request.Headers["X-MiGO-Site"].ToString();
                if (!request.Headers.ContainsKey("X-MiGO-Site") && body.RootElement is { ValueKind: JsonValueKind.Array }
                    && body.RootElement.GetArrayLength() == 0)
                {
                    var sites = await directory.ListAsync(actors[index], timeout.Token);
                    return sites is null ? Results.StatusCode(503) : Results.Json(new { sites });
                }
                if (!Guid.TryParseExact(selection, "D", out var key) || key.ToString("D") != selection)
                    return Results.BadRequest();
                var result = await directory.FindAsync(actors[index], key, body.RootElement, timeout.Token);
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
            await RunWebAsync(JsonSerializer.Serialize(new { api, proofs, booking, keys }), ct);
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
