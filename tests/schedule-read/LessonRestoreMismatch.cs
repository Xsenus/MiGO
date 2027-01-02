using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

// The first sealed choice must match completely before the second one is
// missing. A denied connection or an unreadable journal is not this scenario.
internal sealed class LessonRestoreMismatch(IServiceSelectionLookup lookup, IServiceBookingHistory history)
    : IServiceSelectionLookup, IServiceBookingHistory
{
    private int selections, entries;
    private Guid booking;

    public async ValueTask<PricedConfirmationResult> LookupSelectionAsync(VerifiedVenueCalendarContext actor,
        SubmittedServiceChoice choice, CancellationToken ct)
    {
        var result = await lookup.LookupSelectionAsync(actor, choice, ct);
        if (++selections == 1 && result is { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } known })
            booking = known.Booking;
        else if (selections != 2 || entries != 2 ||
            result is not { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null })
            throw new ProofFailure("Expected one known lesson followed by a missing receipt.");
        return result;
    }

    public async ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext actor,
        ServiceHistoryQuery query, CancellationToken ct)
    {
        var row = await history.FindAsync(actor, query, ct);
        if (row is null || row.Booking != booking || !query.Matches(row) ||
            (++entries == 1 ? query.Booking is not null : query.Booking != booking))
            throw new ProofFailure("Earlier lesson history mismatch.");
        return row;
    }

    internal async Task RejectAsync(DirectoryInfo vault, string marker, DirectoryInfo destination,
        IDataProtectionProvider keys, HistoryStaffSessions sessions, HistoryStaffSessions.Ticket ticket,
        CancellationToken ct)
    {
        var before = File.ReadAllBytes(Path.Combine(vault.FullName, "latest.bin"));
        if (await ServiceLessonRecovery.RestoreAsync(vault, marker, destination, keys, sessions, ticket,
                this, this, ct) is not null || selections != 2 || entries != 2 || Path.Exists(destination.FullName) ||
            destination.Parent!.EnumerateDirectories(".migo-lessons-*").Any() ||
            !before.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(vault.FullName, "latest.bin"))))
            throw new ProofFailure("A partial restore changed the journal or occupied the destination.");
    }

    // On the PG copy, leave all tables and the controller's original archive
    // intact. Fork only the synthetic file pair, then journal a later choice
    // without dispatching it. Both generations use the same protection scope.
    internal async Task RejectLaterAsync(DirectoryInfo root, DirectoryInfo vault, string marker,
        DirectoryInfo destination, IDataProtectionProvider keys, HistoryStaffSessions sessions,
        HistoryStaffSessions.Ticket ticket, SubmittedServiceChoice later, CancellationToken ct)
    {
        var fork = root.CreateSubdirectory("fork");
        var copy = fork.CreateSubdirectory("vault");
        var staff = ticket.Staff;
        using (var original = new ServiceLessonBackup(vault, true))
        using (new ServiceLessonBackup(copy, false))
        {
            original.RequireCurrent(Convert.FromHexString(marker));
            File.Copy(Path.Combine(vault.FullName, "latest.bin"), Path.Combine(copy.FullName, "latest.bin"));
        }
        var previous = new DirectoryInfo(Path.Combine(fork.FullName, "prior"));
        if (await ServiceLessonRecovery.RestoreAsync(copy, marker, previous, keys, sessions, ticket,
            lookup, history, ct) != 1) throw new ProofFailure("Missing original lesson before the fork.");
        string next;
        using (var journal = new ServiceLessonJournal(new(Path.Combine(previous.FullName, "working")),
            new(Path.Combine(previous.FullName, "register")), copy, keys, staff.Actor, staff.Venue, true))
        {
            var first = journal.Attach(staff.Actor, staff.Venue).Values.Single();
            var shown = new ServiceLessonRead.Option(later.Displayed.QuoteId,
                ServiceLessonRead.Local(later.Displayed.Window.Start), ServiceLessonRead.Local(later.Displayed.Window.End),
                later.Selection.Minutes, "1150");
            var document = ServiceChoiceDocument.Encode(later) ?? throw new ProofFailure("Invalid later choice.");
            journal.Remember(new(first.Partition, SHA256.HashData(ticket.Recovery.ToByteArray()),
                first.Checked with { Options = [shown] }, later.Key, document) { View = ticket.View });
            next = journal.BackupId();
        }
        if (!next.StartsWith("02", StringComparison.Ordinal)) throw new ProofFailure("Missing second generation.");
        await RejectAsync(copy, next, destination, keys, sessions, ticket, ct);
    }
}
