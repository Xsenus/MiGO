using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// Labels and court order belong to the server's site configuration. Both the directory and
// each receipt read must check them against the live D2 assignment and the D5 catalogue.
internal sealed record HistoryVenue(Guid Tenant, Guid Venue, string Name, string Zone, Guid[] Courts)
{
    internal const int MaxCourts = 64;

    internal BookingSelection Assignment(StandAccountScope account) =>
        new(new(Tenant, RoleScopeKind.Venue, Venue), account.AccountId);

    internal bool Valid => Tenant != Guid.Empty && Venue != Guid.Empty &&
        !string.IsNullOrWhiteSpace(Name) && Name.Length <= 80 && !Name.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(Zone) && Zone.Length <= 80 &&
        Courts is { Length: > 0 and <= MaxCourts } && !Courts.Contains(Guid.Empty) && Courts.Distinct().Count() == Courts.Length;
}

internal readonly record struct ServiceHistoryLookup(ServiceHistoryEntry? Entry, bool Unavailable = false);

internal interface IServiceHistoryAccess : IServiceBookingHistory
{
    ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext actor, HistoryVenue[] candidates, CancellationToken ct);
    ValueTask<ServiceHistoryLookup> LookupAsync(VerifiedVenueCalendarContext actor, ServiceHistoryQuery query,
        CancellationToken ct);

    // Existing booking recovery only uses a positively verified match.
    async ValueTask<ServiceHistoryEntry?> IServiceBookingHistory.FindAsync(VerifiedVenueCalendarContext actor,
        ServiceHistoryQuery query, CancellationToken ct) =>
        await LookupAsync(actor, query, ct) is { Unavailable: false } result ? result.Entry : null;
}

internal sealed class ServiceHistoryDirectory
{
    internal sealed record Site(Guid Key, Guid Context, string Name, string Zone, int Courts);
    private readonly IServiceHistoryAccess history;
    internal sealed record Edition(long Revision, HistoryVenue[] Sites);
    private readonly ConcurrentDictionary<Guid, Edition> clubs;
    private readonly Dictionary<Guid, HistoryOrderFile>? files;
    private readonly DirectoryInfo? orderRoot;

    internal ServiceHistoryDirectory(IServiceHistoryAccess history, IEnumerable<HistoryVenue> configured,
        DirectoryInfo? sharedOrders = null, IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint>? handover = null)
    {
        this.history = history;
        clubs = new(configured.GroupBy(v => v.Tenant).ToDictionary(g => g.Key, g =>
        {
            var sites = g.ToArray();
            if (sites.Length > 32 || sites.Any(v => !v.Valid) ||
                sites.DistinctBy(v => v.Venue).Count() != sites.Length ||
                sites.DistinctBy(v => v.Name.Trim(), StringComparer.OrdinalIgnoreCase).Count() != sites.Length ||
                sites.SelectMany(v => v.Courts).Distinct().Count() != sites.Sum(v => v.Courts.Length))
                throw new ArgumentException("Expected unambiguous venue and court assignments.", nameof(configured));
            return new Edition(1, sites.Select(v => v with { Courts = [.. v.Courts] }).ToArray());
        }));
        if (handover is not null && sharedOrders is null)
            throw new ArgumentException("Expected a shared order directory.", nameof(sharedOrders));
        if (sharedOrders is null) return;
        orderRoot = sharedOrders;
        files = [];
        foreach (var (tenant, edition) in clubs)
        {
            // Partial handover must not silently open the remaining clubs without a minimum.
            var file = handover is null ? new HistoryOrderFile(sharedOrders, edition.Sites)
                : HistoryOrderFile.Resume(sharedOrders, edition.Sites, handover.GetValueOrDefault(tenant));
            if (file is not null) files.Add(tenant, file);
        }
    }

    internal IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint> LastSeenOrders()
    {
        var result = new Dictionary<Guid, HistoryOrderFile.Checkpoint>();
        if (files is not null)
            foreach (var (tenant, file) in files)
                if (file.LastSeen() is { } seen) result.Add(tenant, seen);
        return result;
    }

    // Serving an independently verified club and being ready to replace every
    // club are different decisions. Never use partial observations for the latter.
    internal DirectoryInfo? OrderRoot => orderRoot;

    internal HistoryOrderFile.Snapshot[]? CaptureOrders() =>
        files is { Count: > 0 } && files.Count == clubs.Count
            ? HistoryOrderFile.CaptureTogether(files.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray())
            : null;

    internal IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint>? CaptureOrdersForHandover() =>
        CaptureOrders()?.ToDictionary(item => item.Proof.Tenant, item => item.Proof).AsReadOnly();

    internal bool ValidOrder(HistoryOrderFile.Snapshot snapshot) =>
        snapshot is { Proof: { } proof } && files?.GetValueOrDefault(proof.Tenant)?.ValidateSnapshot(snapshot) is not null;

    internal string? BackupOrders(FileInfo destination) =>
        orderRoot is not null && CaptureOrders() is { } items
            ? HistoryOrderBackup.Save(orderRoot, destination, items) : null;

    internal bool MatchesOrderBackup(string digest) =>
        CaptureOrders() is { } items && HistoryOrderBackup.Matches(items, digest);

    internal bool RestoreOrders(FileInfo backup, string expectedDigest, DirectoryInfo destination) =>
        files is null && HistoryOrderBackup.Restore(backup, expectedDigest, destination,
            clubs.OrderBy(pair => pair.Key).Select(pair => pair.Value.Sites).ToArray());

    internal bool MatchesHandover(IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint>? expected) =>
        expected is not null && expected.Count == clubs.Count && CaptureOrdersForHandover() is { } current &&
        current.All(pair => expected.TryGetValue(pair.Key, out var value) && value == pair.Value);

    internal bool InitializeOrder(Guid tenant) =>
        files is not null && files.TryGetValue(tenant, out var file) && file.Initialize();

    // Missing shared state must never fall back to the initial order.
    private Edition? Current(Guid tenant) => files is null
        ? clubs.GetValueOrDefault(tenant) : files.GetValueOrDefault(tenant)?.Read();

    internal long Revision(Guid tenant) => Current(tenant)?.Revision ?? 0;

    // Trusted server input only. A complete single-club file may change the display order
    // of existing courts. It cannot move courts, create venues or change D2/D4 access.
    internal bool TryReload(Guid tenant, long expectedRevision, Stream source)
    {
        if (Current(tenant) is not { } current || current.Revision != expectedRevision ||
            expectedRevision == long.MaxValue) return false;
        var parsed = ServiceHistoryCatalog.Load(history, source);
        if (parsed.clubs.Count != 1 || !parsed.clubs.TryGetValue(tenant, out var next) ||
            next.Sites.Length != current.Sites.Length) return false;
        var changed = false;
        for (var i = 0; i < current.Sites.Length; i++)
        {
            var before = current.Sites[i];
            var after = next.Sites[i];
            if (before.Venue != after.Venue || before.Name != after.Name || before.Zone != after.Zone ||
                !before.Courts.ToHashSet().SetEquals(after.Courts)) return false;
            changed |= !before.Courts.SequenceEqual(after.Courts);
        }
        if (!changed) return false;
        var update = new Edition(current.Revision + 1, next.Sites);
        return files is null ? clubs.TryUpdate(tenant, update, current) : files[tenant].Replace(current, update);
    }

    // This is a public selection, not an authorization token. Bind each displayed court
    // number to its resource so a previously opened form can never target a new mapping.
    // Keep the independent calendar partition stable for pending booking documents.
    private static Guid Key(VerifiedVenueCalendarContext actor, HistoryVenue venue)
    {
        var selection = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format = "migo.history.site.v1",
            Assignment = CalendarPartition.For(venue.Assignment(actor.Session.Scope)),
            venue.Name, venue.Zone, venue.Courts
        });
        return new Guid(SHA256.HashData(selection).AsSpan(0, 16), bigEndian: true);
    }

    // Let a form retain the same venue clock across a new court list. Context is only
    // for comparison within an authorized list, never a selector for a receipt.
    private static Guid FormContext(VerifiedVenueCalendarContext actor, HistoryVenue venue)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format = "migo.history.form.v1",
            Assignment = CalendarPartition.For(venue.Assignment(actor.Session.Scope)),
            venue.Name, venue.Zone
        });
        return new Guid(SHA256.HashData(data).AsSpan(0, 16), bigEndian: true);
    }

    // Empty = no eligible sites. A failed or inconsistent directory cannot be displayed as complete.
    internal async ValueTask<Site[]?> ListAsync(VerifiedVenueCalendarContext actor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!PostgresVenueAuthority.ValidContext(actor) || !clubs.ContainsKey(actor.Session.Scope.TenantId)) return [];
        if (Current(actor.Session.Scope.TenantId) is not { } edition) return null;
        var sites = edition.Sites;
        var ids = await history.AllowedAsync(actor, sites, ct);
        ct.ThrowIfCancellationRequested();
        if (ids is null || ids.Distinct().Count() != ids.Length) return null;
        var result = sites.Where(site => ids.Contains(site.Venue))
            .Select(site => new Site(Key(actor, site), FormContext(actor, site), site.Name, site.Zone, site.Courts.Length)).ToArray();
        return result.Length == ids.Length && Revision(actor.Session.Scope.TenantId) == edition.Revision
            ? result : null;
    }

    internal async ValueTask<ServiceHistoryRead.Reply?> FindAsync(VerifiedVenueCalendarContext actor,
        Guid key, JsonElement body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!PostgresVenueAuthority.ValidContext(actor) || key == Guid.Empty) return new(null);
        var tenant = actor.Session.Scope.TenantId;
        if (!clubs.ContainsKey(tenant)) return new(null);
        if (Current(tenant) is not { } edition) return new(null) { Unavailable = true };
        if (edition.Sites.SingleOrDefault(v => Key(actor, v) == key) is not { } site) return new(null);
        // A public key selects a candidate only. No cached authorization from the list.
        var result = await new ServiceHistoryRead(history, site).FindAsync(actor, body, ct);
        ct.ThrowIfCancellationRequested();
        return result is null ? null : Revalidate(tenant, edition.Revision, result);
    }

    // Called after the lookup and again after the host's final asynchronous device check.
    // An unreadable order cannot prove a miss. A valid new order invalidates the old selection.
    internal ServiceHistoryRead.Reply Revalidate(Guid tenant, long revision, ServiceHistoryRead.Reply result)
    {
        if (!clubs.ContainsKey(tenant)) return new(null);
        if (result.Unavailable || revision <= 0) return new(null) { Unavailable = true };
        var current = Revision(tenant);
        if (current == 0) return new(null) { Unavailable = true };
        return current == revision ? result : new(null);
    }
}
