using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Api.Modules.Booking;

// Bounded to this private stand. No key, club, staff ID or receipt comes from the device.
// The private host can opt into this capability independently of the lesson reader.
internal sealed class ServiceLessonOrder(ServiceLessonRead lessons, HistoryStaffSessions sessions,
    VerifiedVenueCalendarContext actor, Guid venue, Func<Guid, string> keyFor, IServiceSelectionLookup lookup,
    Func<ServiceLessonConfirmation, HistoryStaffSessions.Ticket, ServiceLessonRead.Option, CancellationToken, Task> dispatch,
    ServiceLessonJournal? journal = null)
{
    internal const int Capacity = 128;
    internal sealed record Receipt(Guid Booking, ServiceLessonRead.Option Choice, string Venue, string Zone,
        int Court, bool WithCoach, ServiceLessonRead.Breakdown Calculation);
    internal sealed record Result(bool Changed, Receipt? Receipt);
    internal sealed record Attempt(Guid Partition, byte[] Proof, ServiceLessonRead.Reply Checked, string Key, string Document)
    {
        [JsonIgnore] public Guid? View { get; init; }
    }
    private readonly ConditionalWeakTable<HistoryStaffSessions.Ticket, ServiceLessonRead.Reply> reviewed = new();
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Attempt> sent = journal?.Attach(actor, venue) ?? [];
    private readonly Guid seed = journal?.Seed ?? Guid.NewGuid();

    private static bool StorageFailure(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException;

    // This value only selects a storage slot in the tab. It is never accepted as authorization.
    internal Guid? Partition(HistoryStaffSessions.Ticket ticket)
    {
        if (ticket.Staff.Actor != actor || ticket.Staff.Venue != venue) return null;
        return PartitionFor(seed, ticket);
    }

    internal static Guid PartitionFor(Guid seed, HistoryStaffSessions.Ticket ticket)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new { Seed = seed, ticket.IssuedUnder });
        return new Guid(SHA256.HashData(data).AsSpan(0, 16), bigEndian: true);
    }

    // Only the result of a successful price check in this same login is eligible.
    internal void Reviewed(HistoryStaffSessions.Ticket ticket, ServiceLessonRead.Reply reply)
    {
        if (ticket.Staff.Actor != actor || ticket.Staff.Venue != venue ||
            reply is not { Calculation: not null, Options: [_] }) return;
        lock (gate) reviewed.AddOrUpdate(ticket, reply with { Options = [reply.Options[0]],
            Calculation = reply.Calculation with { Parts = [.. reply.Calculation.Parts] } });
    }

    internal async Task<Result> RunAsync(HistoryStaffSessions.Ticket ticket, JsonElement displayed, bool confirm,
        CancellationToken ct, Guid? recovery = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Partition(ticket) is not { } partition || recovery == Guid.Empty ||
            (confirm && recovery.HasValue)) throw new ClubFailure("denied");
        var choice = ServiceLessonRead.Parse(displayed) ?? throw new JsonException();
        Attempt? original;
        lock (gate)
        {
            sent.TryGetValue(choice.Quote, out original);
            if (original is null && confirm &&
                (!reviewed.TryGetValue(ticket, out var checkedPage) || checkedPage.Options[0] != choice))
                return new(true, null);
        }
        if (original is null && confirm)
        {
            var key = keyFor(choice.Quote);
            var pending = await ServiceLessonConfirmation.PrepareAsync(lessons, actor, venue, displayed, key, ct, ticket.View);
            await sessions.RequireOpenAsync(ticket, ct);
            bool send = false;
            lock (gate)
            {
                if (!sent.TryGetValue(choice.Quote, out original))
                {
                    if (pending is null || sent.Count >= Capacity || sent.Values.Any(item => item.Key == key) ||
                        !reviewed.TryGetValue(ticket, out var latest) || latest.Options[0] != choice ||
                        !pending.MatchesReview(latest))
                        return new(true, null);
                    // Publish the exact recovery document before the first I/O with the writer.
                    original = new(partition, SHA256.HashData(ticket.Recovery.ToByteArray()), latest, key,
                        pending.LookupDocument) { View = ticket.View };
                    // Rates already live in the immutable PostgreSQL price document.
                    // Keep the protected v1 lookup journal free of a second price copy.
                    try { journal?.Remember(original with { Checked = latest with { Calculation = null } }); }
                    catch (Exception error) when (StorageFailure(error))
                    {
                        throw new ClubFailure("unavailable");
                    }
                    sent.Add(choice.Quote, original);
                    send = true;
                }
            }
            if (send)
            {
                if (journal is not null)
                {
                    await sessions.RequireOpenAsync(ticket, ct);
                    try { journal.RequirePublished(); }
                    catch (Exception error) when (StorageFailure(error)) { throw new ClubFailure("unavailable"); }
                    ct.ThrowIfCancellationRequested();
                }
                await dispatch(pending!, ticket, choice, ct);
            }
        }

        // A missing receipt is inconclusive, including while another request is still in flight.
        // Never initiate or repeat a write from this path.
        if (original is null) return new(false, null);
        var page = original.Checked;
        if (page.Options[0] != choice || original.Partition != partition ||
            (recovery is { } proof && !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(proof.ToByteArray()), original.Proof)) ||
            (ticket.View != original.View && (!recovery.HasValue ||
                original.View is { } view && sessions.IsOpen(view))))
            throw new ClubFailure("denied");
        return new(false, await ServiceChoiceDocument.FindLessonAsync(lookup, actor, venue, original, ct));
    }
}
