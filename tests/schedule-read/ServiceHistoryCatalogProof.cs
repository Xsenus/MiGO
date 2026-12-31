using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

internal static class ServiceHistoryCatalogProof
{
    internal static ServiceHistoryDirectory Open(IServiceHistoryAccess history)
    {
        using var source = File.OpenRead(Path.Combine("infra", "stand", "d5-history-directory.json"));
        return ServiceHistoryCatalog.Load(history, source);
    }

    // The source and restored processes independently read the server configuration and the
    // scoped PG18 catalog. Only the parent compares their results, after the processes exit.
    internal static async Task<(Guid[] Keys, string Evidence)> CaptureAsync(ServiceHistoryDirectory directory,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, Guid booking, CancellationToken ct)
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

        var local = JsonSerializer.SerializeToElement(new object[] { 1, "2044-01-15T09:05:00.000000+01:00" });
        var byTime = await directory.FindAsync(a, keys[0], local, ct);
        if (byTime?.Receipt is not { Court: 1, WithCoach: true, Currency: "XXX", MinorUnits: "1100",
            Zone: "Europe/Berlin" } receipt || receipt.Booking != booking)
            throw new ProofFailure("Directory did not identify the original court and price.");
        var number = JsonSerializer.SerializeToElement(new[] { receipt.Booking });
        if (await directory.FindAsync(a, keys[0], number, ct) != byTime ||
            await directory.FindAsync(a, keys[1], number, ct) is not { Receipt: null } ||
            await directory.FindAsync(b, keys[0], number, ct) is not { Receipt: null } ||
            await directory.FindAsync(b, keys[2], number, ct) is not { Receipt: null } ||
            await directory.FindAsync(revoked, keys[0], number, ct) is not { Receipt: null })
            throw new ProofFailure("History directory crossed a venue, club or session boundary.");

        var payload = JsonSerializer.SerializeToUtf8Bytes(new { Format = "D5/directory/v1", own, other, receipt });
        return (keys, "D5 directory evidence: " + Convert.ToHexString(SHA256.HashData(payload)));
    }
}
