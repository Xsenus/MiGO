using Microsoft.AspNetCore.DataProtection;

namespace MiGO.Api.Modules.Booking;

// A server-only comparison. Neither path has a booking writer or returns an
// individual receipt. A failed installation can be retried at the same path.
internal static class ServiceLessonRecovery
{
    internal static async ValueTask<int?> RestoreAsync(DirectoryInfo vault, string expected, DirectoryInfo destination,
        IDataProtectionProvider keys, HistoryStaffSessions sessions, HistoryStaffSessions.Ticket ticket,
        IServiceSelectionLookup lookup, IServiceBookingHistory history, CancellationToken ct)
    {
        await sessions.RequireOpenAsync(ticket, ct);
        var staff = ticket.Staff;
        using var source = new ServiceLessonBackup(vault, true);
        return await source.RestoreAsync(expected, destination,
            bytes => ServiceLessonJournal.ReadBackup(bytes, keys, staff.Actor, staff.Venue),
            snapshot => MatchesAsync(snapshot.Seed, snapshot.Attempts, sessions, ticket, lookup, history, ct), ct);
    }

    // Independently recheck the published files when reopening after a restart.
    internal static async ValueTask<int?> VerifyAsync(ServiceLessonJournal journal, HistoryStaffSessions sessions,
        HistoryStaffSessions.Ticket ticket, IServiceSelectionLookup lookup, IServiceBookingHistory history,
        CancellationToken ct)
    {
        await sessions.RequireOpenAsync(ticket, ct);
        var staff = ticket.Staff;
        var attempts = journal.Attach(staff.Actor, staff.Venue);
        journal.RequirePublished();
        if (!await MatchesAsync(journal.Seed, attempts.Values, sessions, ticket, lookup, history, ct)) return null;
        journal.RequirePublished();
        ct.ThrowIfCancellationRequested();
        return attempts.Count;
    }

    private static async ValueTask<bool> MatchesAsync(Guid seed, IReadOnlyCollection<ServiceLessonOrder.Attempt> attempts,
        HistoryStaffSessions sessions, HistoryStaffSessions.Ticket ticket, IServiceSelectionLookup lookup,
        IServiceBookingHistory history, CancellationToken ct)
    {
        var partition = ServiceLessonOrder.PartitionFor(seed, ticket);
        var quotes = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in attempts)
        {
            if (item is not { View: null, Checked.Options: [var shown] } || item.Partition != partition ||
                !quotes.Add(shown.Quote) || !keys.Add(item.Key)) return false;
        }
        foreach (var item in attempts)
        {
            await sessions.RequireOpenAsync(ticket, ct);
            if (!await ServiceChoiceDocument.MatchesLessonAsync(lookup, history, ticket.Staff.Actor, ticket.Staff.Venue,
                item, ct)) return false;
        }
        await sessions.RequireOpenAsync(ticket, ct);
        ct.ThrowIfCancellationRequested();
        return true;
    }
}
