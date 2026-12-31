using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MiGO.Api.Modules.Booking;

// Stand operator only. The trusted register must survive independently of both
// the working volume and the immutable copies. Never infer acceptance from a
// filename, a timestamp, or the absence of a previous record.
internal sealed class HistoryOrderJournal(DirectoryInfo vault, DirectoryInfo register)
{
    internal enum Action { Enroll, Sync, Check }

    private FileInfo Copy(string digest) => new(Path.Combine(vault.FullName, $"orders-{digest}.json"));
    private string Lease => Path.Combine(register.FullName, "accepted.lock");
    private string Marker => Path.Combine(register.FullName, "accepted.sha256");

    private static bool Outside(DirectoryInfo root, DirectoryInfo other)
    {
        var relative = Path.GetRelativePath(root.FullName, other.FullName);
        return Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool Separate(DirectoryInfo left, DirectoryInfo right) =>
        Outside(left, right) && Outside(right, left);

    private bool Ready(DirectoryInfo orders) =>
        Separate(orders, vault) && Separate(orders, register) && Separate(vault, register) &&
        Directory.Exists(vault.FullName) && Directory.Exists(register.FullName) &&
        !File.GetAttributes(vault.FullName).HasFlag(FileAttributes.ReparsePoint) &&
        !File.GetAttributes(register.FullName).HasFlag(FileAttributes.ReparsePoint);

    private FileStream Acquire(bool enroll) => new(Lease, enroll ? FileMode.CreateNew : FileMode.Open,
        FileAccess.Write, FileShare.None);

    private string? Accepted()
    {
        if (File.GetAttributes(Marker).HasFlag(FileAttributes.ReparsePoint)) return null;
        using var input = new FileStream(Marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != 64) return null;
        Span<byte> bytes = stackalloc byte[64];
        input.ReadExactly(bytes);
        var digest = Encoding.ASCII.GetString(bytes);
        return input.ReadByte() == -1 && digest.All(char.IsAsciiHexDigitUpper) &&
            !Copy(digest).Attributes.HasFlag(FileAttributes.ReparsePoint) ? digest : null;
    }

    private static bool CanAdvance(ServiceHistoryDirectory directory, HistoryOrderFile.Snapshot[] previous,
        HistoryOrderFile.Snapshot[] current)
    {
        if (previous.Length != current.Length) return false;
        for (var i = 0; i < previous.Length; i++)
        {
            if (!directory.ValidOrder(previous[i])) return false;
            var before = previous[i].Proof;
            var after = current[i].Proof;
            if (before.Tenant != after.Tenant || before.Catalog != after.Catalog ||
                after.Revision < before.Revision || after.Revision == before.Revision && after != before)
                return false;
        }
        return true;
    }

    internal bool Run(ServiceHistoryDirectory directory, Action action)
    {
        try
        {
            if (directory.OrderRoot is not { } working || !Ready(working) ||
                File.GetAttributes(working.FullName).HasFlag(FileAttributes.ReparsePoint)) return false;
            var enroll = action == Action.Enroll;
            if (enroll && (vault.EnumerateFileSystemInfos().Any() || register.EnumerateFileSystemInfos().Any()))
                return false;

            // An unavailable publisher must not consume the one-time enrollment.
            if (directory.CaptureOrders() is not { } current || HistoryOrderBackup.Encode(current) is not { } bytes)
                return false;
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            using var owner = Acquire(enroll);
            if (!enroll)
            {
                if (Accepted() is not { } accepted ||
                    HistoryOrderBackup.Read(Copy(accepted), accepted) is not { } previous ||
                    !CanAdvance(directory, previous.Clubs, current)) return false;
                if (digest == accepted) return directory.MatchesOrderBackup(digest);
                if (action != Action.Sync) return false;
            }

            // A crash before publishing the digest may leave an unaccepted copy.
            // Reuse it only for a matching, independently captured live snapshot.
            var target = Copy(digest);
            if (!target.Exists) HistoryOrderFile.StageNew(target, bytes);
            if (File.GetAttributes(target.FullName).HasFlag(FileAttributes.ReparsePoint) ||
                HistoryOrderBackup.Read(target, digest) is null || !directory.MatchesOrderBackup(digest)) return false;
            HistoryOrderFile.PublishAccepted(register, Encoding.ASCII.GetBytes(digest), enroll);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    internal bool Recover(ServiceHistoryDirectory catalog, DirectoryInfo destination)
    {
        try
        {
            if (!Ready(destination)) return false;
            using var owner = Acquire(enroll: false);
            return Accepted() is { } digest && catalog.RestoreOrders(Copy(digest), digest, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
