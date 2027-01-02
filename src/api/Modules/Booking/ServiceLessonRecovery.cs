namespace MiGO.Api.Modules.Booking;

// A single-use server-side check of an unopened restored journal. No booking
// writer, retry, tab proof, or individual receipt is part of this interface.
internal static class ServiceLessonRecovery
{
    internal static async ValueTask<int?> VerifyAsync(ServiceLessonJournal journal, HistoryStaffSessions sessions,
        HistoryStaffSessions.Ticket ticket, IServiceSelectionLookup lookup, IServiceBookingHistory history,
        CancellationToken ct)
    {
        await sessions.RequireOpenAsync(ticket, ct);
        var staff = ticket.Staff;
        var attempts = journal.Attach(staff.Actor, staff.Venue);
        journal.RequirePublished();
        var partition = ServiceLessonOrder.PartitionFor(journal.Seed, ticket);
        if (attempts.Values.Any(item => item.Partition != partition || item.View is not null)) return null;

        foreach (var item in attempts.Values)
        {
            await sessions.RequireOpenAsync(ticket, ct);
            if (!await ServiceChoiceDocument.MatchesLessonAsync(lookup, history, staff.Actor, staff.Venue, item, ct))
                return null;
        }
        await sessions.RequireOpenAsync(ticket, ct);
        journal.RequirePublished();
        ct.ThrowIfCancellationRequested();
        return attempts.Count;
    }
}
