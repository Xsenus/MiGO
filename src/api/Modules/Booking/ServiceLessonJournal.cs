using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// One private stand, one writer, one trusted local directory. Provisioning a new
// journal and reopening a required one are deliberately different operations.
internal sealed class ServiceLessonJournal : IDisposable
{
    private sealed record Snapshot(Guid Seed, ServiceLessonOrder.Attempt[] Attempts);
    private const int MaxBytes = 512 * 1024;
    private readonly FileStream lease;
    private readonly string path;
    private readonly IDataProtector protector;
    private readonly string scope;
    private readonly Lock gate = new();
    private byte[] published;
    private bool attached, closed;
    private Snapshot current;
    internal Guid Seed => current.Seed;

    private static string Scope(VerifiedVenueCalendarContext actor, Guid venue) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            actor.RegisteredPublicId, actor.Session.Scope.TenantId, actor.Session.Scope.AccountId, Venue = venue
        })));

    internal ServiceLessonJournal(DirectoryInfo root, IDataProtectionProvider keys,
        VerifiedVenueCalendarContext actor, Guid venue, bool resume)
    {
        if (!PostgresVenueAuthority.ValidContext(actor) || venue == Guid.Empty || !root.Exists ||
            root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new ArgumentException("Invalid lesson storage.");
        scope = Scope(actor, venue);
        protector = keys.CreateProtector("MiGO.D5.LessonAttempts.v1").CreateProtector(scope);
        path = Path.Combine(root.FullName, "lessons.bin");
        lease = new FileStream(path + ".lock", resume ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (resume)
            {
                published = Read();
                current = JsonSerializer.Deserialize<Snapshot>(protector.Unprotect(published))
                    ?? throw new InvalidDataException("Missing lesson snapshot.");
                if (current.Seed == Guid.Empty || current.Attempts is not { Length: <= ServiceLessonOrder.Capacity })
                    throw new InvalidDataException("Invalid lesson snapshot.");
            }
            else
            {
                current = new(Guid.NewGuid(), []);
                published = Publish(current, replace: false);
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private byte[] Read()
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Invalid lesson file length.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private byte[] Publish(Snapshot snapshot, bool replace)
    {
        var bytes = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(snapshot));
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Lesson snapshot too large.");
        var staging = path + "." + Guid.NewGuid().ToString("N");
        var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(staging, path, overwrite: replace);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }
        if (!Read().AsSpan().SequenceEqual(bytes)) throw new IOException("Lesson snapshot not published.");
        return bytes;
    }

    internal Dictionary<Guid, ServiceLessonOrder.Attempt> Attach(VerifiedVenueCalendarContext actor, Guid venue)
    {
        lock (gate)
        {
            if (closed || attached || scope != Scope(actor, venue)) throw new InvalidOperationException();
            attached = true;
            return current.Attempts.ToDictionary(item => item.Checked.Options.Single().Quote);
        }
    }

    // Only the protected lookup documents are retained. The book, current logins,
    // staff cookie, view and the tab's recovery proof do not survive a restart here.
    internal void Remember(ServiceLessonOrder.Attempt attempt)
    {
        lock (gate)
        {
            if (closed || !attached || current.Attempts.Length >= ServiceLessonOrder.Capacity ||
                !Read().AsSpan().SequenceEqual(published)) throw new IOException("Lesson journal unavailable.");
            var next = new Snapshot(current.Seed, [.. current.Attempts, attempt]);
            published = Publish(next, replace: true);
            current = next;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            lease.Dispose();
        }
    }
}
