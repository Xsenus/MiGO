using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// One private stand, one writer, two separate trusted directories. Provisioning a new
// journal and reopening a required one are deliberately different operations.
internal sealed class ServiceLessonJournal : IDisposable
{
    private sealed record Snapshot(Guid Seed, ServiceLessonOrder.Attempt[] Attempts);
    private readonly ServiceLessonStorage storage;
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

    internal ServiceLessonJournal(DirectoryInfo root, DirectoryInfo register, IDataProtectionProvider keys,
        VerifiedVenueCalendarContext actor, Guid venue, bool resume)
    {
        if (!PostgresVenueAuthority.ValidContext(actor) || venue == Guid.Empty) throw new ArgumentException("Invalid lesson storage.");
        scope = Scope(actor, venue);
        protector = keys.CreateProtector("MiGO.D5.LessonAttempts.v1").CreateProtector(scope);
        storage = new(root, register, resume);
        try
        {
            if (resume)
            {
                var (revision, published) = storage.Open();
                current = JsonSerializer.Deserialize<Snapshot>(protector.Unprotect(published))
                    ?? throw new InvalidDataException("Missing lesson snapshot.");
                if (current.Seed == Guid.Empty || current.Attempts?.Length != revision)
                    throw new InvalidDataException("Invalid lesson snapshot.");
            }
            else
            {
                current = new(Guid.NewGuid(), []);
                Publish(current);
            }
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    private void Publish(Snapshot snapshot)
    {
        storage.Stage(snapshot.Attempts.Length, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
        storage.Accept();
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
            storage.RequireCurrent();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            storage.Dispose();
        }
    }
}
