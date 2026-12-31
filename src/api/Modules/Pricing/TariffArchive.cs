using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.Pricing;

// Selected separately by the trusted server. A checksum cannot identify the latest revision
// or authorize a plan when the manifest is supplied by the same caller as the bytes.
internal sealed record TariffManifest(TariffScope Scope, int Revision, Guid? Version, int Length, string Sha256);

internal sealed record TariffArchive(TariffManifest Manifest, byte[] Contents)
{
    internal const int MaxRevisions = 256;
    private const int MaxBytes = MaxRevisions * 65536;

    internal static bool ValidManifest(TariffManifest expected) =>
        expected is { Scope.Valid: true, Revision: >= 1 and <= MaxRevisions,
            Length: > 0 and <= MaxBytes, Sha256.Length: 64 } &&
        expected.Version != Guid.Empty && (expected.Revision != 1 || expected.Version is not null) &&
        expected.Sha256.All(char.IsAsciiHexDigitUpper);
    private sealed record Entry(Guid? Version, string Document);
    private sealed record Snapshot(int Format, Entry[] Entries);
    private static readonly JsonSerializerOptions Settings = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal static TariffArchive Encode(TariffPublication[] history)
    {
        var entries = history.Select(p=>new Entry(p.Active?.Id, p.Encode())).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(1, entries), Settings);
        var head = history[^1];
        return new(new(head.Scope, checked((int)head.Revision), head.Active?.Id, bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes))), bytes);
    }

    // Only a new reader is installed. No session, permission, pending offer or writer can be
    // recovered from the archive. Historical rates are never installed as the current price.
    internal static TariffHistory? Restore(TariffScope? authorized, TariffManifest? expected, ReadOnlySpan<byte> contents)
    {
        if (authorized is not { Valid: true } scope || expected is null || !ValidManifest(expected) ||
            expected.Scope != scope || contents.Length != expected.Length)
            return null;
        var bytes = contents.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected.Sha256) return null;
        Snapshot? snapshot;
        try { snapshot = JsonSerializer.Deserialize<Snapshot>(bytes, Settings); }
        catch (JsonException) { return null; }
        if (snapshot is not { Format: 1, Entries: { } entries } || entries.Length != expected.Revision ||
            !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(snapshot, Settings)))
            return null;
        var history = new TariffPublication[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i] is not { } entry ||
                TariffPublication.Decode(scope, i + 1, entry.Version, entry.Document) is not { } publication)
                return null;
            history[i] = publication;
        }
        var head = history[^1];
        if (head.Active?.Id != expected.Version ||
            TariffSource.FromArchive(head, history[..^1]) is not { } reader)
            return null;
        return new(reader, Array.AsReadOnly(history));
    }
}

internal sealed record TariffHistory(TariffSource Reader, IReadOnlyList<TariffPublication> Publications);
