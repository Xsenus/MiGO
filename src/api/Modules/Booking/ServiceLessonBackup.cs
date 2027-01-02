using static MiGO.Api.Modules.Booking.ServiceLessonStorage;

namespace MiGO.Api.Modules.Booking;

// One independently trusted volume per assignment. Keep exactly one sealed
// snapshot and no key material. The lease spans the entire lifetime of a writer.
internal sealed class ServiceLessonBackup : IDisposable
{
    private readonly FileStream lease;
    private readonly DirectoryInfo vault;
    private readonly string latest;

    internal static void Separate(DirectoryInfo vault, DirectoryInfo other)
    {
        if (!Outside(vault, other) || !Outside(other, vault))
            throw new ArgumentException("Overlapping lesson storage.");
    }

    internal ServiceLessonBackup(DirectoryInfo vault, bool resume)
    {
        if (!vault.Exists || Link(vault.FullName)) throw new ArgumentException("Invalid lesson vault.");
        this.vault = vault;
        latest = Path.Combine(vault.FullName, "latest.bin");
        lease = LockFile(latest + ".lock", resume);
    }

    internal void RequireCurrent(ReadOnlySpan<byte> expected)
    {
        ObjectDisposedException.ThrowIf(!lease.CanWrite, this);
        if (expected.IsEmpty || !expected.SequenceEqual(Checkpoint(expected[0], Read(latest, MaxBytes))))
            throw new InvalidDataException("Lesson snapshot and independent backup differ.");
    }

    internal void Publish(byte[] payload, ReadOnlySpan<byte> accepted, ReadOnlySpan<byte> prior)
    {
        ObjectDisposedException.ThrowIf(!lease.CanWrite, this);
        var revision = prior.IsEmpty ? 0 : prior[0] + 1;
        if (revision > ServiceLessonOrder.Capacity || payload.Length is <= 0 or > MaxBytes ||
            !accepted.SequenceEqual(Checkpoint(revision, payload)))
            throw new InvalidDataException("Invalid lesson backup publication.");
        if (!prior.IsEmpty) RequireCurrent(prior);
        Replace(latest, payload, overwrite: !prior.IsEmpty);
        RequireCurrent(accepted);
    }

    // Only the operator supplies the independently retained checkpoint. The
    // browser never selects a file, destination, fingerprint or key ring.
    internal async ValueTask<int?> RestoreAsync(string expected, DirectoryInfo destination,
        Func<byte[], ServiceLessonJournal.Snapshot> decode,
        Func<ServiceLessonJournal.Snapshot, ValueTask<bool>> reconcile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(!lease.CanWrite, this);
        Separate(vault, destination);
        if (destination.Parent is not { Exists: true } parent || Link(parent.FullName) ||
            Path.Exists(destination.FullName)) throw new IOException("Expected a fresh lesson destination.");
        var payload = Read(latest, MaxBytes);
        var snapshot = decode(payload);
        var revision = snapshot.Attempts.Length;
        var mark = Checkpoint(revision, payload);
        if (Convert.ToHexString(mark) != expected) throw new InvalidDataException("Unexpected lesson backup.");

        var stage = new DirectoryInfo(Path.Combine(parent.FullName, $".migo-lessons-{Guid.NewGuid():N}"));
        if (Path.Exists(stage.FullName)) throw new IOException("Unexpected lesson staging directory.");
        stage.Create();
        bool installed = false;
        try
        {
            var working = stage.CreateSubdirectory("working");
            var register = stage.CreateSubdirectory("register");
            using (var fresh = new ServiceLessonStorage(working, register, false))
                fresh.Install(revision, payload);
            using (var check = new ServiceLessonStorage(working, register, true))
            {
                check.Open();
                if (!check.Accepted.SequenceEqual(mark)) throw new IOException("Lesson installation changed.");
                // Keep both leases until the last D2 check. No incomplete or
                // mismatched pair is ever published at the requested path.
                if (!await reconcile(snapshot)) return null;
                if (Link(parent.FullName) || Link(stage.FullName) || Link(working.FullName) ||
                    Link(register.FullName) || Link(vault.FullName))
                    throw new InvalidDataException("Lesson storage changed during recovery.");
                check.RequireCurrent();
            }
            RequireCurrent(mark);
            if (Path.Exists(destination.FullName)) throw new IOException("Lesson destination became occupied.");
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage.FullName, destination.FullName);
            installed = true;
            return revision;
        }
        finally
        {
            if (!installed && Directory.Exists(stage.FullName) && !Link(parent.FullName) && !Link(stage.FullName))
            {
                // Only files owned by this attempt, never the caller's destination.
                Clean(stage, "working", "lessons.bin.lock", revision % 2 == 0 ? "lessons.bin" : "lessons.alt.bin");
                Clean(stage, "register", "accepted.bin.lock", "accepted.bin");
                stage.Delete();
            }
        }
    }

    private static void Clean(DirectoryInfo stage, string name, string leaseName, string fileName)
    {
        var path = Path.Combine(stage.FullName, name);
        if (!Directory.Exists(path) || Link(path)) return;
        File.Delete(Path.Combine(path, leaseName));
        File.Delete(Path.Combine(path, fileName));
        Directory.Delete(path);
    }

    public void Dispose() => lease.Dispose();
}
