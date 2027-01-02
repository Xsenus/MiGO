using System.Runtime.CompilerServices;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Api.Modules.Booking;

// Bounded to this private stand. No key, club, staff ID or receipt comes from the device.
// The private host can opt into this capability independently of the lesson reader.
internal sealed class ServiceLessonOrder(ServiceLessonRead lessons, HistoryStaffSessions sessions,
    VerifiedVenueCalendarContext actor, Guid venue, Func<Guid, string> keyFor, IServiceSelectionLookup lookup,
    Func<ServiceLessonConfirmation, HistoryStaffSessions.Ticket, ServiceLessonRead.Option, CancellationToken, Task> dispatch)
{
    internal sealed record Receipt(Guid Booking, ServiceLessonRead.Option Choice, string Venue, string Zone,
        int Court, bool WithCoach);
    internal sealed record Result(bool Changed, Receipt? Receipt);
    private sealed record Attempt(Guid View, Guid Recovery, PostgresVenueAuthority.VenueStamp Stamp,
        ServiceLessonRead.Reply Checked, string Key, string Document);
    private readonly ConditionalWeakTable<HistoryStaffSessions.Ticket, ServiceLessonRead.Reply> reviewed = new();
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Attempt> sent = [];
    private PostgresVenueAuthority.VenueStamp? grant;
    private Guid partition;

    // This value only selects a storage slot in the tab. It is never accepted as authorization.
    internal Guid? Partition(HistoryStaffSessions.Ticket ticket)
    {
        if (ticket.Staff.Actor != actor || ticket.Staff.Venue != venue) return null;
        lock (gate)
        {
            if (grant != ticket.IssuedUnder)
            {
                grant = ticket.IssuedUnder;
                partition = Guid.NewGuid();
            }
            return partition;
        }
    }

    // Only the result of a successful price check in this same login is eligible.
    internal void Reviewed(HistoryStaffSessions.Ticket ticket, ServiceLessonRead.Reply reply)
    {
        if (ticket.Staff.Actor != actor || ticket.Staff.Venue != venue ||
            reply is not { Calculation: not null, Options: [_] }) return;
        lock (gate) reviewed.AddOrUpdate(ticket, reply with { Options = [reply.Options[0]], Calculation = null });
    }

    internal async Task<Result> RunAsync(HistoryStaffSessions.Ticket ticket, JsonElement displayed, bool confirm,
        CancellationToken ct, Guid? recovery = null)
    {
        ct.ThrowIfCancellationRequested();
        if (ticket.Staff.Actor != actor || ticket.Staff.Venue != venue || recovery == Guid.Empty ||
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
                    if (pending is null || sent.Count >= 128 || sent.Values.Any(item => item.Key == key) ||
                        !reviewed.TryGetValue(ticket, out var latest) || latest.Options[0] != choice)
                        return new(true, null);
                    // Publish the exact recovery document before the first I/O with the writer.
                    original = new(ticket.View, ticket.Recovery, ticket.IssuedUnder, latest, key, pending.LookupDocument);
                    sent.Add(choice.Quote, original);
                    send = true;
                }
            }
            if (send) await dispatch(pending!, ticket, choice, ct);
        }

        // A missing receipt is inconclusive, including while another request is still in flight.
        // Never initiate or repeat a write from this path.
        if (original is null) return new(false, null);
        var page = original.Checked;
        if (page.Options[0] != choice || original.Stamp != ticket.IssuedUnder ||
            (recovery.HasValue && recovery != original.Recovery) ||
            (ticket.View != original.View && (!recovery.HasValue || sessions.IsOpen(original.View))))
            throw new ClubFailure("denied");
        var booking = await ServiceChoiceDocument.FindBookingAsync(lookup, actor, original.Document, ct);
        return new(false, booking is { } id ? new(id, choice, page.Venue, page.Zone, page.Court, page.WithCoach) : null);
    }
}
