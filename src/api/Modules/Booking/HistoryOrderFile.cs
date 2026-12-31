using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.Booking;

// Optional stand configuration on one trusted local volume. Each club owns a separate
// publication record, two alternating slots and a writer lock. No browser path,
// booking, credential or grant is persisted.
internal sealed class HistoryOrderFile
{
    // Kept by a trusted server outside the order files. Never read a handover
    // from the volume being recovered or from a browser request.
    internal sealed record Checkpoint(Guid Tenant, string Catalog, long Revision, string Checksum);
    internal sealed record Snapshot(Checkpoint Proof, Guid[][] Courts);
    private sealed record Payload(int Version, Guid Tenant, string Catalog, long Revision, Guid[][] Courts);
    private sealed record Document(Payload Order, string Checksum);
    private sealed record Publication(long Revision, string Checksum);
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 5
    };
    private const int Limit = 128 * 1024;
    private readonly string path, lease, publication, catalog;
    private readonly Guid tenant;
    private readonly HistoryVenue[] baseline;
    private readonly Lock gate = new();
    private long observed;
    private string? checksum;

    internal HistoryOrderFile(DirectoryInfo root, HistoryVenue[] initial)
    {
        tenant = initial[0].Tenant;
        baseline = initial;
        // Bind to this club's complete ordered input, including names, zones and placements.
        catalog = Digest(initial);
        path = Path.Combine(root.FullName, $"{tenant:N}.courts.json");
        lease = path + ".lock";
        publication = path + ".current";
    }

    private string Slot(long revision) => revision % 2 == 1 ? path : path + ".alternate";

    internal static HistoryOrderFile? Resume(DirectoryInfo root, HistoryVenue[] initial, Checkpoint? minimum)
    {
        if (minimum is not { Revision: > 0, Checksum.Length: 64 } || minimum.Tenant != initial[0].Tenant ||
            !minimum.Checksum.All(char.IsAsciiHexDigitUpper)) return null;
        var file = new HistoryOrderFile(root, initial);
        if (minimum.Catalog != file.catalog) return null;
        file.observed = minimum.Revision;
        file.checksum = minimum.Checksum;
        return file;
    }

    // Snapshot the last verified observation, even if the disk is unavailable now.
    // A handover does not assert that a more recent, unseen publication is absent.
    internal Checkpoint? LastSeen()
    {
        lock (gate) return checksum is null ? null : new(tenant, catalog, observed, checksum);
    }

    // Only during planned replacement on a trusted volume. Take the normal writer
    // leases without waiting, read the whole set, release it before any caller code.
    // This cannot keep publishers stopped after returning to the operator.
    internal static Snapshot[]? CaptureTogether(HistoryOrderFile[] files)
    {
        var leases = new List<FileStream>(files.Length);
        try
        {
            foreach (var file in files)
                leases.Add(new FileStream(file.lease, FileMode.Open, FileAccess.Write, FileShare.None));
            var result = new List<Snapshot>(files.Length);
            foreach (var file in files)
            {
                lock (file.gate)
                {
                    if (file.ReadLocked() is not { } current || file.checksum is null) return null;
                    // ReadLocked deserializes a fresh order. No array is shared with the publisher.
                    result.Add(new(new(file.tenant, file.catalog, current.Revision, file.checksum),
                        current.Sites.Select(site => site.Courts).ToArray()));
                }
            }
            return result.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    private static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Format)));

    // Explicit, one-time provisioning. Merely opening a desk never repairs a lost file
    // with an old configuration. The lock file survives process exit and publication.
    internal bool Initialize() => Write(null, new(1, baseline));

    // Called only for a new private staging directory. Never reset a shared order in place.
    internal bool Restore(Snapshot snapshot) =>
        ValidateSnapshot(snapshot) is { } edition && Write(null, edition);

    internal ServiceHistoryDirectory.Edition? ValidateSnapshot(Snapshot snapshot)
    {
        if (snapshot is not { Proof.Revision: > 0, Courts: not null }) return null;
        var proof = snapshot.Proof;
        var order = new Payload(1, proof.Tenant, proof.Catalog, proof.Revision, snapshot.Courts);
        return Validate(order, proof.Checksum);
    }

    internal bool Replace(ServiceHistoryDirectory.Edition expected, ServiceHistoryDirectory.Edition next) =>
        Write(expected, next);

    private bool Write(ServiceHistoryDirectory.Edition? expected, ServiceHistoryDirectory.Edition next)
    {
        var order = new Payload(1, tenant, catalog, next.Revision, next.Sites.Select(v => v.Courts).ToArray());
        var document = new Document(order, Digest(order));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Format);
        if (bytes.Length > Limit) return false;
        lock (gate)
        {
            if (expected is null && observed != 0) return false;
            try
            {
                // All publishers take this same club-specific handle BEFORE comparing
                // revisions. No stream supplied by the editor is read under this lock.
                using var owner = new FileStream(lease, expected is null ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.Write, FileShare.None);
                if (expected is not null && (ReadLocked() is not { } current ||
                    current.Revision != expected.Revision || !current.Sites.Zip(expected.Sites).All(pair =>
                        pair.First.Courts.SequenceEqual(pair.Second.Courts)))) return false;
                if (expected is null && (File.Exists(publication) || File.Exists(Slot(2)))) return false;
                // Only the second rename commits the order. A stopped writer leaves
                // the previous publication and its active slot untouched.
                var marker = new Publication(next.Revision, document.Checksum);
                Stage(Slot(next.Revision), bytes, overwrite: expected is not null);
                Stage(publication, JsonSerializer.SerializeToUtf8Bytes(marker, Format), overwrite: expected is not null);
                observed = next.Revision;
                checksum = document.Checksum;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    internal static void StageNew(FileInfo target, byte[] bytes) => Stage(target.FullName, bytes, overwrite: false);

    internal static void PublishAccepted(DirectoryInfo register, byte[] bytes, bool enroll) =>
        Stage(Path.Combine(register.FullName, "accepted.sha256"), bytes, overwrite: !enroll);

    private static void Stage(string target, byte[] bytes, bool overwrite)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, target, overwrite);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }

    private static T? Load<T>(string file, int max) where T : class
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length <= 0 || length > max) return null;
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || JsonSerializer.Deserialize<T>(bytes, Format) is not { } parsed)
            return null;
        return bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(parsed, Format)) ? parsed : null;
    }

    internal ServiceHistoryDirectory.Edition? Read()
    {
        lock (gate) return ReadLocked();
    }

    private ServiceHistoryDirectory.Edition? ReadLocked()
    {
        try
        {
            if (Load<Publication>(publication, 256) is not { Revision: > 0 } marker ||
                marker.Revision < observed || marker.Revision == observed && marker.Checksum != checksum ||
                Load<Document>(Slot(marker.Revision), Limit) is not { } document) return null;
            if (document.Order.Revision != marker.Revision || document.Checksum != marker.Checksum ||
                Validate(document.Order, document.Checksum) is not { } valid ||
                Load<Publication>(publication, 256) != marker) return null;
            observed = valid.Revision;
            checksum = document.Checksum;
            return valid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private ServiceHistoryDirectory.Edition? Validate(Payload order, string expected)
    {
        if (order.Version != 1 || order.Tenant != tenant || order.Catalog != catalog ||
            order.Courts.Length != baseline.Length || expected != Digest(order)) return null;
        var sites = new HistoryVenue[baseline.Length];
        for (var i = 0; i < sites.Length; i++)
        {
            var courts = order.Courts[i];
            var before = baseline[i];
            if (courts is null || courts.Length != before.Courts.Length ||
                !before.Courts.ToHashSet().SetEquals(courts) ||
                order.Revision == 1 && !before.Courts.SequenceEqual(courts)) return null;
            sites[i] = before with { Courts = courts };
        }
        return new(order.Revision, sites);
    }
}
