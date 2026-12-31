using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

internal static class ServiceHistoryCatalogProof
{
    internal static ServiceHistoryDirectory Open(IServiceHistoryAccess history, DirectoryInfo? sharedOrders = null)
    {
        using var source = File.OpenRead(Path.Combine("infra", "stand", "d5-history-directory.json"));
        return ServiceHistoryCatalog.Load(history, source, sharedOrders);
    }

    internal static ServiceHistoryDirectory Resume(IServiceHistoryAccess history, DirectoryInfo root,
        ServiceHistoryDirectory previous)
    {
        var handover = previous.CaptureOrdersForHandover()
            ?? throw new ProofFailure("D5 handover could not verify every published order.");
        using var source = File.OpenRead(Path.Combine("infra", "stand", "d5-history-directory.json"));
        var next = ServiceHistoryCatalog.Resume(history, source, root, handover);
        if (!next.MatchesHandover(handover))
            throw new ProofFailure("D5 orders changed during handover.");
        return next;
    }

    internal static void Reorder(ServiceHistoryDirectory directory, Guid tenant, long from = 1)
    {
        using var order = File.OpenRead(Path.Combine("infra", "stand", "d5-history-order-a.json"));
        if (!directory.TryReload(tenant, from, order) || directory.Revision(tenant) != from + 1)
            throw new ProofFailure("D5 could not publish the second Berlin court order.");
    }

    internal sealed record Snapshot(Guid[] Keys, Guid[] Contexts, Guid ReorderedKey, string Evidence, ServiceHistoryDirectory.Site[] Sites,
        ServiceHistoryRead.Reply Original, JsonElement ByTime, JsonElement ByNumber,
        ServiceHistoryDirectory.Site WestSite, ServiceHistoryRead.Summary West);

    internal static async Task CheckPublishedAsync(ServiceHistoryDirectory fresh, Snapshot snapshot,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, CancellationToken ct)
    {
        var card = snapshot.Original.Receipt! with { Court = 2 };
        var time = JsonSerializer.SerializeToElement(new object[] { 2, card.Start });
        var westNumber = JsonSerializer.SerializeToElement(new[] { snapshot.West.Booking });
        if (fresh.Revision(a.Session.Scope.TenantId) != 4 || fresh.Revision(b.Session.Scope.TenantId) != 1 ||
            await fresh.ListAsync(a, ct) is not [var berlin, var east] ||
            berlin != (snapshot.Sites[0] with { Key = snapshot.ReorderedKey }) || east != snapshot.Sites[1] ||
            await fresh.ListAsync(b, ct) is not [var west] || west != snapshot.WestSite ||
            await CheckWestAsync(fresh, b, west.Key, ct) != snapshot.West ||
            (await fresh.FindAsync(a, berlin.Key, time, ct))?.Receipt != card ||
            (await fresh.FindAsync(a, berlin.Key, snapshot.ByNumber, ct))?.Receipt != card ||
            await fresh.FindAsync(a, berlin.Key, snapshot.ByTime, ct) is not { Receipt: null } ||
            await fresh.FindAsync(a, snapshot.Keys[0], snapshot.ByNumber, ct) is not { Receipt: null } ||
            await fresh.FindAsync(a, berlin.Key, westNumber, ct) is not { Receipt: null } ||
            await fresh.FindAsync(b, west.Key, snapshot.ByNumber, ct) is not { Receipt: null } ||
            await fresh.FindAsync(revoked, berlin.Key, snapshot.ByNumber, ct) is not { Receipt: null })
            throw new ProofFailure("D5 reopened desk lost the published order, a receipt or its scope.");
    }

    internal static async Task<ServiceHistoryRead.Summary> CheckWestAsync(ServiceHistoryDirectory directory,
        VerifiedVenueCalendarContext actor, Guid key, CancellationToken ct)
    {
        const string start = "2044-01-15T14:05:00.000000+00:00";
        const string end = "2044-01-15T14:50:00.000000+00:00";
        var local = JsonSerializer.SerializeToElement(new object[] { 1, start });
        var found = await directory.FindAsync(actor, key, local, ct);
        if (found?.Receipt is not { Court: 1, WithCoach: true, Start: start, End: end,
                Zone: "UTC", Currency: "XXX", MinorUnits: "1800" } receipt || receipt.Booking == Guid.Empty ||
            await directory.FindAsync(actor, key, JsonSerializer.SerializeToElement(new[] { receipt.Booking }), ct) != found ||
            await directory.FindAsync(actor, key,
                JsonSerializer.SerializeToElement(new object[] { 1, "2044-01-15T08:05:00.000000+00:00" }), ct)
                is not { Receipt: null })
            throw new ProofFailure("West history lost its own price or assigned it to the legacy booking.");
        return receipt;
    }

    // The source and restored processes independently read the server configuration and the
    // scoped PG18 catalog. Only the parent compares their results, after the processes exit.
    internal static async Task<Snapshot> CaptureAsync(IServiceHistoryAccess history,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, Guid booking, CancellationToken ct)
    {
        var directory = Open(history);
        var own = await directory.ListAsync(a, ct);
        var other = await directory.ListAsync(b, ct);
        if (own is not [{ Name: "Берлин", Zone: "Europe/Berlin", Courts: 2 },
                { Name: "Новосибирск", Zone: "Asia/Novosibirsk", Courts: 1 }] ||
            other is not [{ Name: "Запад", Zone: "UTC", Courts: 1 }] ||
            await directory.ListAsync(revoked, ct) is not { Length: 0 } ||
            await directory.ListAsync(a with { RegisteredPublicId = b.RegisteredPublicId }, ct) is not { Length: 0 })
            throw new ProofFailure("Incorrect D2 history directory.");
        var keys = new[] { own[0].Key, own[1].Key, other[0].Key };
        var contexts = own.Concat(other).Select(site => site.Context).ToArray();
        var handles = keys.Concat(contexts).ToArray();
        if (handles.Contains(Guid.Empty) || handles.Distinct().Count() != 6)
            throw new ProofFailure("Shared venue selection across assignments.");

        var local = JsonSerializer.SerializeToElement(new object[] { 1, "2044-01-15T09:05:00.000000+01:00" });
        var byTime = await directory.FindAsync(a, keys[0], local, ct);
        if (byTime?.Receipt is not { Court: 1, WithCoach: true, Currency: "XXX", MinorUnits: "1100",
            Zone: "Europe/Berlin" } receipt || receipt.Booking != booking)
            throw new ProofFailure("Directory did not identify the original court and price.");
        var number = JsonSerializer.SerializeToElement(new[] { receipt.Booking });
        var westReceipt = await CheckWestAsync(directory, b, keys[2], ct);
        var westNumber = JsonSerializer.SerializeToElement(new[] { westReceipt.Booking });
        if (westReceipt.Booking == booking ||
            await directory.FindAsync(a, keys[0], westNumber, ct) is not { Receipt: null } ||
            await directory.FindAsync(a, keys[2], westNumber, ct) is not { Receipt: null } ||
            await directory.FindAsync(b, keys[0], westNumber, ct) is not { Receipt: null })
            throw new ProofFailure("West booking number crossed clubs.");
        if (await directory.FindAsync(a, keys[0], number, ct) != byTime ||
            await directory.FindAsync(a, own[0].Context, number, ct) is not { Receipt: null } ||
            await directory.FindAsync(a, keys[1], number, ct) is not { Receipt: null } ||
            await directory.FindAsync(b, keys[0], number, ct) is not { Receipt: null } ||
            await directory.FindAsync(b, keys[2], number, ct) is not { Receipt: null } ||
            await directory.FindAsync(revoked, keys[0], number, ct) is not { Receipt: null })
            throw new ProofFailure("History directory crossed a venue, club or session boundary.");

        Reorder(directory, a.Session.Scope.TenantId);
        var next = await directory.ListAsync(a, ct);
        if (next is not [var berlin, var east] || handles.Contains(berlin.Key) || berlin.Key == Guid.Empty ||
            berlin != (own[0] with { Key = berlin.Key }) || east != own[1] ||
            await directory.ListAsync(b, ct) is not [var west] || west != other[0] ||
            await CheckWestAsync(directory, b, west.Key, ct) != westReceipt ||
            directory.Revision(b.Session.Scope.TenantId) != 1)
            throw new ProofFailure("A court reorder changed another club, venue or form context.");
        var newTime = JsonSerializer.SerializeToElement(new object[] { 2, receipt.Start });
        var byNewTime = await directory.FindAsync(a, berlin.Key, newTime, ct);
        if (byNewTime?.Receipt != (receipt with { Court = 2 }) ||
            await directory.FindAsync(a, berlin.Key, number, ct) != byNewTime ||
            await directory.FindAsync(a, berlin.Key, local, ct) is not { Receipt: null } ||
            await directory.FindAsync(a, keys[0], number, ct) is not { Receipt: null } ||
            await directory.FindAsync(b, berlin.Key, number, ct) is not { Receipt: null } ||
            await directory.FindAsync(revoked, berlin.Key, number, ct) is not { Receipt: null })
            throw new ProofFailure("The live directory changed the receipt or accepted the old court number.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format = "D5/directory/v3", own, other, receipt, westReceipt, next, reordered = byNewTime.Receipt
        });
        return new(keys, contexts, berlin.Key, "D5 directory evidence: " + Convert.ToHexString(SHA256.HashData(payload)),
            own, byTime, local, number, other[0], westReceipt);
    }

    // Restored database, existing read-only logins, no HTTP. Rotate the first operation
    // each round and check every response, including warmup, outside the measured interval.
    internal static async Task<string> MeasureAsync(ServiceHistoryDirectory directory,
        VerifiedVenueCalendarContext actor, Snapshot expected, CancellationToken ct)
    {
        const int count = 100;
        var micros = new[] { new long[count], new long[count], new long[count] };
        for (int round = 0; round < count + 6; round++)
        {
            for (int i = 0; i < 3; i++)
            {
                var operation = (i + round) % 3;
                var query = operation == 1 ? expected.ByNumber : expected.ByTime;
                var start = Stopwatch.GetTimestamp();
                var sites = operation == 0 ? await directory.ListAsync(actor, ct) : null;
                var reply = operation == 0 ? null : await directory.FindAsync(actor, expected.Keys[0], query, ct);
                var elapsed = Stopwatch.GetElapsedTime(start).Ticks / 10;
                ct.ThrowIfCancellationRequested();
                if (operation == 0 ? sites is null || !sites.SequenceEqual(expected.Sites) : reply != expected.Original)
                    throw new ProofFailure("Directory or receipt changed during measurement.");
                if (round >= 6) micros[operation][round - 6] = elapsed;
            }
        }

        static string Percentiles(long[] times)
        {
            Array.Sort(times);
            return FormattableString.Invariant($"{times[49]}/{times[94]}/{times[98]}");
        }
        return "D5 directory us list/id/time n=100 p50/p95/p99: " + string.Join(" ", micros.Select(Percentiles));
    }
}
