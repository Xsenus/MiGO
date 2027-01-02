using System.Security.Cryptography;

namespace MiGO.Api.Modules.Booking;

// A single stand writer. Keep the trusted acceptance record outside the volume
// being restored. An unreferenced slot is NEVER evidence that dispatch was allowed.
internal sealed class ServiceLessonStorage : IDisposable
{
    internal const int MaxBytes = 512 * 1024;
    private const int MarkerSize = 1 + SHA256.HashSizeInBytes;
    private readonly FileStream writer, control;
    private readonly string working, marker;
    private byte[]? accepted, pending;
    private readonly bool resume;

    internal ReadOnlySpan<byte> Accepted => accepted ?? throw new InvalidOperationException();

    internal static bool Outside(DirectoryInfo parent, DirectoryInfo child)
    {
        var relative = Path.GetRelativePath(parent.FullName, child.FullName);
        return Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static bool Link(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    internal static FileStream LockFile(string path, bool resume)
    {
        if (resume && File.Exists(path) && Link(path)) throw new InvalidDataException("Unexpected lease link.");
        return new FileStream(path, resume ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }

    internal ServiceLessonStorage(DirectoryInfo root, DirectoryInfo register, bool resume)
    {
        if (!Outside(root, register) || !Outside(register, root) || !root.Exists || !register.Exists ||
            Link(root.FullName) || Link(register.FullName))
            throw new ArgumentException("Expected separate trusted lesson directories.");
        working = root.FullName;
        this.resume = resume;
        marker = Path.Combine(register.FullName, "accepted.bin");
        writer = LockFile(Path.Combine(working, "lessons.bin.lock"), resume);
        try { control = LockFile(marker + ".lock", resume); }
        catch { writer.Dispose(); throw; }
    }

    private string Slot(int revision) => Path.Combine(working, revision % 2 == 0 ? "lessons.bin" : "lessons.alt.bin");

    internal static byte[] Read(string path, int max)
    {
        if (Link(path)) throw new InvalidDataException("Unexpected lesson file link.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length <= 0 || file.Length > max) throw new InvalidDataException("Invalid lesson file length.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static byte[] Checkpoint(int revision, byte[] bytes)
    {
        var mark = new byte[MarkerSize];
        mark[0] = checked((byte)revision);
        SHA256.HashData(bytes, mark.AsSpan(1));
        return mark;
    }

    internal (int Revision, byte[] Payload) Open()
    {
        ObjectDisposedException.ThrowIf(!writer.CanWrite, this);
        if (!resume || accepted is not null) throw new InvalidOperationException();
        var mark = Read(marker, MarkerSize);
        if (mark.Length != MarkerSize || mark[0] > ServiceLessonOrder.Capacity)
            throw new InvalidDataException("Invalid lesson checkpoint.");
        var bytes = Read(Slot(mark[0]), MaxBytes);
        if (!mark.AsSpan().SequenceEqual(Checkpoint(mark[0], bytes)))
            throw new InvalidDataException("Lesson snapshot does not match the trusted checkpoint.");
        accepted = mark;
        return (mark[0], bytes);
    }

    internal static void Replace(string path, byte[] bytes, bool overwrite)
    {
        var staging = path + "." + Guid.NewGuid().ToString("N");
        var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(staging, path, overwrite);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }
        if (!Read(path, bytes.Length).AsSpan().SequenceEqual(bytes))
            throw new IOException("Lesson publication did not match.");
    }

    // Install only in a freshly provisioned, unpublished pair of directories.
    internal void Install(int revision, byte[] bytes)
    {
        ObjectDisposedException.ThrowIf(!writer.CanWrite, this);
        if (resume || pending is not null || accepted is not null) throw new InvalidOperationException();
        if (revision is < 0 or > ServiceLessonOrder.Capacity || bytes.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("Invalid lesson backup.");
        var mark = Checkpoint(revision, bytes);
        Replace(Slot(revision), bytes, overwrite: false);
        Replace(marker, mark, overwrite: false);
        accepted = mark;
        RequireCurrent();
    }

    internal void RequireCurrent()
    {
        if (accepted is null) return;
        if (!Read(marker, MarkerSize).AsSpan().SequenceEqual(accepted) ||
            !Checkpoint(accepted[0], Read(Slot(accepted[0]), MaxBytes)).AsSpan().SequenceEqual(accepted))
            throw new IOException("Lesson publication changed.");
    }

    // Only the marker replacement commits. Until then a restart opens the prior
    // slot even when a complete, newer protected payload is already on disk.
    internal void Stage(int revision, byte[] bytes)
    {
        ObjectDisposedException.ThrowIf(!writer.CanWrite, this);
        if (pending is not null) throw new IOException("Reopen the lesson journal after an interrupted publication.");
        if (resume && accepted is null) throw new InvalidOperationException();
        if (revision != (accepted is null ? 0 : accepted[0] + 1) || revision > ServiceLessonOrder.Capacity ||
            bytes.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Invalid lesson publication.");
        RequireCurrent();
        var destination = Slot(revision);
        if (File.Exists(destination) && Link(destination)) throw new InvalidDataException("Unexpected lesson slot link.");
        Replace(destination, bytes, overwrite: revision != 0);
        pending = Checkpoint(revision, bytes);
    }

    internal void Accept()
    {
        ObjectDisposedException.ThrowIf(!writer.CanWrite, this);
        var next = pending ?? throw new InvalidOperationException();
        RequireCurrent();
        var revision = next[0];
        if (!Checkpoint(revision, Read(Slot(revision), MaxBytes)).AsSpan().SequenceEqual(next))
            throw new IOException("Staged lesson changed before acceptance.");
        Replace(marker, next, overwrite: revision != 0);
        accepted = next;
        RequireCurrent();
        pending = null;
    }

    public void Dispose()
    {
        control.Dispose();
        writer.Dispose();
    }
}
