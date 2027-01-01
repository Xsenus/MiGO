using System.Runtime.CompilerServices;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Api.Modules.Booking;

// One server-assigned D5 operation. No key, club, staff ID or receipt comes from the device.
// The private host can opt into this capability independently of the lesson reader.
internal sealed class ServiceLessonOrder(ServiceLessonRead lessons, HistoryStaffSessions sessions,
    VerifiedVenueCalendarContext actor, Guid venue, string key, IServiceSelectionLookup lookup,
    Func<ServiceLessonConfirmation, HistoryStaffSessions.Ticket, ServiceLessonRead.Option, CancellationToken, Task> dispatch)
{
    internal sealed record Receipt(Guid Booking, ServiceLessonRead.Option Choice, string Venue, string Zone,
        int Court, bool WithCoach);
    internal sealed record Result(bool Changed, Receipt? Receipt);
    private sealed record Attempt(Guid View, ServiceLessonRead.Reply Checked, string Document);
    private readonly ConditionalWeakTable<HistoryStaffSessions.Ticket, ServiceLessonRead.Reply> reviewed = new();
    private readonly Lock gate = new();
    private Attempt? sent;

    // Only the result of a successful price check in this same login is eligible.
    internal void Reviewed(HistoryStaffSessions.Ticket ticket, ServiceLessonRead.Reply reply)
    {
        if (ticket.Staff.Actor != actor || ticket.Staff.Venue != venue ||
            reply is not { Calculation: not null, Options: [_] }) return;
        lock (gate) reviewed.AddOrUpdate(ticket, reply with { Options = [reply.Options[0]], Calculation = null });
    }

    internal async Task<Result> RunAsync(HistoryStaffSessions.Ticket ticket, JsonElement displayed, bool confirm,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ticket.Staff.Actor != actor || ticket.Staff.Venue != venue) throw new ClubFailure("denied");
        var choice = ServiceLessonRead.Parse(displayed) ?? throw new JsonException();
        Attempt? original;
        lock (gate)
        {
            original = sent;
            if (original is null && confirm &&
                (!reviewed.TryGetValue(ticket, out var checkedPage) || checkedPage.Options[0] != choice))
                return new(true, null);
        }
        if (original is null && confirm)
        {
            var pending = await ServiceLessonConfirmation.PrepareAsync(lessons, actor, venue, displayed, key, ct, ticket.View);
            await sessions.RequireOpenAsync(ticket, ct);
            bool send = false;
            lock (gate)
            {
                if (sent is null)
                {
                    if (pending is null || !reviewed.TryGetValue(ticket, out var latest) || latest.Options[0] != choice)
                        return new(true, null);
                    // Publish the exact recovery document before the first I/O with the writer.
                    sent = new(ticket.View, latest, pending.LookupDocument);
                    send = true;
                }
                original = sent;
            }
            if (send) await dispatch(pending!, ticket, choice, ct);
        }

        // A missing receipt is inconclusive, including while another request is still in flight.
        // Never initiate or repeat a write from this path.
        if (original is null) return new(false, null);
        var page = original.Checked;
        if (ticket.View != original.View || page.Options[0] != choice) throw new ClubFailure("denied");
        var booking = await ServiceChoiceDocument.FindBookingAsync(lookup, actor, original.Document, ct);
        return new(false, booking is { } id ? new(id, choice, page.Venue, page.Zone, page.Court, page.WithCoach) : null);
    }
}
