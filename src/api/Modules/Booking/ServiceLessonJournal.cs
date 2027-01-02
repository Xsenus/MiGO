using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// One private stand, one writer, separate working, register and backup volumes. Provisioning a new
// journal and reopening a required one are deliberately different operations.
internal sealed class ServiceLessonJournal : IDisposable
{
    private sealed record Snapshot(Guid Seed, ServiceLessonOrder.Attempt[] Attempts);
    private readonly ServiceLessonStorage storage;
    private readonly ServiceLessonBackup backup;
    private readonly IDataProtector protector;
    private readonly string scope;
    private readonly Lock gate = new();
    private bool attached, closed;
    private Snapshot current;
    internal Guid Seed => current.Seed;

    private static string Scope(VerifiedVenueCalendarContext actor, Guid venue) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            actor.RegisteredPublicId, actor.Session.Scope.TenantId, actor.Session.Scope.AccountId, Venue = venue
        })));

    private static IDataProtector Protector(IDataProtectionProvider keys, VerifiedVenueCalendarContext actor, Guid venue)
    {
        if (!PostgresVenueAuthority.ValidContext(actor) || venue == Guid.Empty) throw new ArgumentException("Invalid lesson storage.");
        return keys.CreateProtector("MiGO.D5.LessonAttempts.v1").CreateProtector(Scope(actor, venue));
    }

    private static Snapshot Decode(IDataProtector protector, byte[] payload)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(protector.Unprotect(payload));
        if (snapshot is not { Attempts.Length: <= ServiceLessonOrder.Capacity } || snapshot.Seed == Guid.Empty)
            throw new InvalidDataException("Invalid lesson snapshot.");
        return snapshot;
    }

    internal static void Restore(DirectoryInfo vault, string expected, DirectoryInfo destination,
        IDataProtectionProvider keys, VerifiedVenueCalendarContext actor, Guid venue)
    {
        var reader = Protector(keys, actor, venue);
        using var source = new ServiceLessonBackup(vault, true);
        source.Restore(expected, destination, bytes => Decode(reader, bytes).Attempts.Length);
    }

    internal ServiceLessonJournal(DirectoryInfo root, DirectoryInfo register, DirectoryInfo vault,
        IDataProtectionProvider keys, VerifiedVenueCalendarContext actor, Guid venue, bool resume)
    {
        protector = Protector(keys, actor, venue);
        scope = Scope(actor, venue);
        ServiceLessonBackup.Separate(vault, root);
        ServiceLessonBackup.Separate(vault, register);
        backup = new(vault, resume);
        try { storage = new(root, register, resume); }
        catch { backup.Dispose(); throw; }
        try
        {
            if (resume)
            {
                var (revision, published) = storage.Open();
                current = Decode(protector, published);
                if (current.Attempts.Length != revision) throw new InvalidDataException("Invalid lesson revision.");
                backup.RequireCurrent(storage.Accepted);
            }
            else
            {
                current = new(Guid.NewGuid(), []);
                Publish(current);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Publish(Snapshot snapshot)
    {
        var payload = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(snapshot));
        ReadOnlySpan<byte> prior = snapshot.Attempts.Length == 0 ? [] : storage.Accepted;
        if (!prior.IsEmpty) backup.RequireCurrent(prior);
        storage.Stage(snapshot.Attempts.Length, payload);
        storage.Accept();
        backup.Publish(payload, storage.Accepted, prior);
    }

    internal string BackupId()
    {
        lock (gate)
        {
            RequirePublished();
            return Convert.ToHexString(storage.Accepted);
        }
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
            if (closed || !attached || current.Attempts.Length >= ServiceLessonOrder.Capacity) throw new IOException("Lesson journal unavailable.");
            var next = new Snapshot(current.Seed, [.. current.Attempts, attempt]);
            Publish(next);
            current = next;
        }
    }

    // Another attempt can legitimately advance the marker during the D2 wait.
    // Our snapshots are append-only, so require the latest accepted state.
    internal void RequirePublished()
    {
        lock (gate)
        {
            if (closed || !attached) throw new IOException("Lesson journal unavailable.");
            if (current.Attempts.Length != storage.Accepted[0]) throw new IOException("Incomplete lesson publication.");
            storage.RequireCurrent();
            backup.RequireCurrent(storage.Accepted);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            try { storage.Dispose(); }
            finally { backup.Dispose(); }
        }
    }
}
