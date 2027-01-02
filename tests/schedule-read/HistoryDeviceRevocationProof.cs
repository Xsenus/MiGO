using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Schedule.ReadProbe;

// Pause only after the actual D5 read has finished and released the one-connection
// writer pool. The already scheduled D2 revocation can then commit before HTTP replies.
internal sealed class HistoryDeviceRevocationProof(PostgresServiceBookingHistory history,
    VerifiedVenueCalendarContext actor, Guid booking) : IServiceHistoryAccess
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int lookups;

    public ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext context, HistoryVenue[] candidates,
        CancellationToken ct) => history.AllowedAsync(context, candidates, ct);

    public async ValueTask<ServiceHistoryLookup> LookupAsync(VerifiedVenueCalendarContext context,
        ServiceHistoryQuery query, CancellationToken ct)
    {
        var result = await history.LookupAsync(context, query, ct);
        var entry = result.Entry;
        if (context != actor || result.Unavailable || entry is not { MinorUnits: 1100 } || entry.Booking != booking)
            throw new ProofFailure("No scoped receipt to hold.");
        // Simulate failure after reading the row. Retry and revocation each need a fresh SQL lookup.
        var sequence = Interlocked.Increment(ref lookups);
        if (sequence == 1) return result with { Unavailable = true };
        if (sequence == 2) return result;
        if (sequence != 3 || !ready.TrySetResult()) throw new ProofFailure("Unexpected receipt lookup.");
        await release.Task.WaitAsync(ct);
        return result;
    }

    internal async Task CheckAsync(Guid venue, VerifiedVenueCalendarContext other, Func<Task> revoke,
        CancellationToken ct)
    {
        var directory = ServiceHistoryCatalogProof.Open(this);
        if (await directory.ListAsync(actor, ct) is not [{ Name: "Берлин" } berlin, ..])
            throw new ProofFailure("No initial venue for the pending reply.");
        var left = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var right = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var profiles = new Dictionary<string, HistoryStaffSessions.Assignment>
        {
            [StaffCodeVerifier.Digest(left)] = new(actor, venue, "A"),
            [StaffCodeVerifier.Digest(right)] = new(other, venue, "B")
        };
        var sessions = new HistoryStaffSessions(TimeProvider.System, digest => profiles.GetValueOrDefault(digest),
            history.CheckStaffAsync);
        var a = await sessions.LoginAsync(left, default, ct);
        var b = await sessions.LoginAsync(right, default, ct);
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var app = StandReceiptHost.CreateReceiptProofHost();
        HistoryStaffHost.Map(app, key, sessions, directory, ct);
        await app.StartAsync(ct);
        try
        {
            using var client = new HttpClient(new HttpClientHandler
            {
                UseCookies = false, UseProxy = false, AllowAutoRedirect = false
            }) { BaseAddress = StandReceiptHost.ReceiptProofAddress(app) };
            client.DefaultRequestHeaders.Add("X-Club-Key", key);
            async Task<HttpResponseMessage> ReadAsync(HistoryStaffSessions.Ticket device, Guid? site)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/local/club/staff/receipts");
                request.Headers.Add(ClubStaff.Header, device.Handle.ToString("N"));
                request.Headers.Add(ClubStaff.Page, device.View.ToString("N"));
                if (site is { } id) request.Headers.Add("X-MiGO-Site", id.ToString("D"));
                request.Content = new ByteArrayContent(site is null ? "[]"u8.ToArray() :
                    JsonSerializer.SerializeToUtf8Bytes(new[] { booking }));
                request.Content.Headers.ContentType = new("application/json");
                return await client.SendAsync(request, ct);
            }

            using var interrupted = await ReadAsync(a, berlin.Key);
            if (interrupted.StatusCode != HttpStatusCode.ServiceUnavailable ||
                (await interrupted.Content.ReadAsByteArrayAsync(ct)).Length != 0)
                throw new ProofFailure("Failed lookup returned a receipt or a false miss.");
            using var foreign = await ReadAsync(b, berlin.Key);
            if (foreign.StatusCode != HttpStatusCode.OK ||
                await foreign.Content.ReadAsStringAsync(ct) != """{"receipt":null}""" || lookups != 1)
                throw new ProofFailure("Another club observed the failed lookup.");
            using var retry = await ReadAsync(a, berlin.Key);
            using var repeated = JsonDocument.Parse(await retry.Content.ReadAsByteArrayAsync(ct));
            if (retry.StatusCode != HttpStatusCode.OK || lookups != 2 ||
                !repeated.RootElement.TryGetProperty("receipt", out var receipt) ||
                receipt.GetProperty("booking").GetGuid() != booking ||
                receipt.GetProperty("minorUnits").GetString() != "1100")
                throw new ProofFailure("Could not repeat the lookup on the original device.");

            var pending = ReadAsync(a, berlin.Key);
            if (await Task.WhenAny(ready.Task, pending) != ready.Task || pending.IsCompleted)
                throw new ProofFailure("HTTP ended before the D2 revocation.");
            await revoke();
            release.SetResult();
            using var denied = await pending;
            if (denied.StatusCode != HttpStatusCode.Forbidden ||
                await denied.Content.ReadAsStringAsync(ct) != """{"error":"denied"}""" ||
                sessions.Logout(a.Handle, a.View))
                throw new ProofFailure("D5 released a revoked reply or retained the device.");
            using var ok = await ReadAsync(b, null);
            using var data = JsonDocument.Parse(await ok.Content.ReadAsByteArrayAsync(ct));
            if (ok.StatusCode != HttpStatusCode.OK || !data.RootElement.TryGetProperty("sites", out var sites) ||
                sites.GetArrayLength() != 1 || sites[0].GetProperty("name").GetString() != "Запад" ||
                !sessions.Logout(b.Handle, b.View))
                throw new ProofFailure("D5 revocation also affected the other club.");
        }
        finally
        {
            release.TrySetCanceled();
            await app.StopAsync(CancellationToken.None);
        }
    }
}
