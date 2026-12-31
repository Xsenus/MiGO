using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.Booking;

// Optional stand configuration on one trusted local volume. Each club owns a separate
// snapshot and writer lock. No browser path, booking, credential or grant is persisted.
internal sealed class HistoryOrderFile
{
    private sealed record Payload(int Version, Guid Tenant, string Catalog, long Revision, Guid[][] Courts);
    private sealed record Document(Payload Order, string Checksum);
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 5
    };
    private const int Limit = 128 * 1024;
    private readonly string path, lease, catalog;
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
    }

    private static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Format)));

    // Explicit, one-time provisioning. Merely opening a desk never repairs a lost file
    // with an old configuration. The lock file survives process exit and publication.
    internal bool Initialize() => Write(null, new(1, baseline));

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
            try
            {
                // All publishers take this same club-specific handle BEFORE comparing
                // revisions. No stream supplied by the editor is read under this lock.
                using var owner = new FileStream(lease, expected is null ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.Write, FileShare.None);
                if (expected is not null && (ReadLocked() is not { } current ||
                    current.Revision != expected.Revision || !current.Sites.Zip(expected.Sites).All(pair =>
                        pair.First.Courts.SequenceEqual(pair.Second.Courts)))) return false;
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var created = false;
                try
                {
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created = true;
                        output.Write(bytes);
                        output.Flush(flushToDisk: true);
                    }
                    File.Move(temp, path, overwrite: expected is not null);
                    created = false;
                    observed = next.Revision;
                    checksum = document.Checksum;
                    return true;
                }
                finally
                {
                    if (created) File.Delete(temp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    internal ServiceHistoryDirectory.Edition? Read()
    {
        lock (gate) return ReadLocked();
    }

    private ServiceHistoryDirectory.Edition? ReadLocked()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = stream.Length;
            if (length is not (> 0 and <= Limit)) return null;
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || JsonSerializer.Deserialize<Document>(bytes, Format) is not { } document)
                return null;
            var order = document.Order;
            if (order.Version != 1 || order.Tenant != tenant || order.Catalog != catalog ||
                order.Revision < 1 || order.Revision < observed || order.Courts.Length != baseline.Length ||
                order.Revision == observed && document.Checksum != checksum ||
                document.Checksum != Digest(order) ||
                !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(document, Format))) return null;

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
            observed = order.Revision;
            checksum = document.Checksum;
            return new(order.Revision, sites);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
