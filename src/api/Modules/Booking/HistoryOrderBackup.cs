using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.Booking;

// Internal server backup for one trusted installation. No paths, D2 state, human
// labels or booking facts in the document. The installer supplies the same v1
// catalog and the accepted digest from outside the recovered directory.
internal static class HistoryOrderBackup
{
    internal sealed record Archive(int Version, HistoryOrderFile.Snapshot[] Clubs);
    private const int Limit = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 7
    };

    internal static byte[]? Encode(HistoryOrderFile.Snapshot[] items)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Archive(1, items), Format);
        return bytes.Length <= Limit ? bytes : null;
    }

    internal static bool Matches(HistoryOrderFile.Snapshot[] items, string digest) =>
        digest is { Length: 64 } && Encode(items) is { } bytes && Convert.ToHexString(SHA256.HashData(bytes)) == digest;

    internal static string? Save(DirectoryInfo source, FileInfo destination, HistoryOrderFile.Snapshot[] items)
    {
        var relative = Path.GetRelativePath(source.FullName, destination.FullName);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal)) return null;
        try
        {
            if (Encode(items) is not { } bytes) return null;
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            HistoryOrderFile.StageNew(destination, bytes);
            return digest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static Archive? Read(FileInfo source, string digest)
    {
        if (digest is not { Length: 64 }) return null;
        using var input = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = input.Length;
        if (length is <= 0 or > Limit) return null;
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(bytes)) != digest) return null;
        var archive = JsonSerializer.Deserialize<Archive>(bytes, Format);
        return archive is { Version: 1, Clubs.Length: > 0 } &&
            bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(archive, Format)) ? archive : null;
    }

    internal static bool Restore(FileInfo source, string digest, DirectoryInfo destination, HistoryVenue[][] baseline)
    {
        try
        {
            if (destination.Parent is not { Exists: true } parent || Path.Exists(destination.FullName) ||
                Read(source, digest) is not { } archive || archive.Clubs.Length != baseline.Length) return false;
            for (var i = 0; i < baseline.Length; i++)
                if (archive.Clubs[i] is not { Proof: { } proof, Courts: not null } ||
                    proof.Tenant != baseline[i][0].Tenant) return false;

            // An unadvertised sibling keeps the final rename on the same volume.
            // A failed club never leaves a partially readable destination.
            var stage = new DirectoryInfo(Path.Combine(parent.FullName, $".migo-orders-{Guid.NewGuid():N}"));
            if (Path.Exists(stage.FullName)) return false;
            stage.Create();
            var installed = false;
            try
            {
                var files = baseline.Select(sites => new HistoryOrderFile(stage, sites)).ToArray();
                for (var i = 0; i < files.Length; i++)
                    if (!files[i].Restore(archive.Clubs[i])) return false;
                var verified = HistoryOrderFile.CaptureTogether(files);
                if (verified is null || !Matches(verified, digest)) return false;
                Directory.Move(stage.FullName, destination.FullName);
                installed = true;
                return true;
            }
            finally
            {
                if (!installed)
                {
                    // Only the files owned by this attempt, named from the trusted catalog.
                    foreach (var sites in baseline)
                    {
                        var path = Path.Combine(stage.FullName, $"{sites[0].Tenant:N}.courts.json");
                        foreach (var suffix in new[] { ".current", "", ".alternate", ".lock" })
                            File.Delete(path + suffix);
                    }
                    stage.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
