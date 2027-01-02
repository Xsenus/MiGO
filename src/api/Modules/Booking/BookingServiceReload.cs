using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

internal enum ServiceReload { Invalid, HistoryChanged, RevisionConflict, Unchanged, Conflict, InUse, Applied }

internal sealed partial class BookingServiceTimes
{
    // One instance shared by all readers and writers of a server. Never hold a monitor across PostgreSQL I/O.
    private readonly Lock publication = new();
    private readonly Dictionary<Confirmation, (Scope Scope, DateTimeOffset Start)> pending = [];

    // A trusted full configuration, not a patch. Re-read the current source on a conflict.
    internal ServiceReload TryReload(string? json)
    {
        var before = history;
        if (Parse(json) is not { } parsed)
            return ServiceReload.Invalid;
        var next = parsed.history;
        var changes = new Dictionary<Scope, DateTimeOffset>();
        foreach (var (scope, existing) in before)
        {
            if (!next.TryGetValue(scope, out var updated) || existing.Length > updated.Length)
                return ServiceReload.HistoryChanged;

            // Both arrays are in descending order. Only newer editions may precede the original sequence.
            int added = updated.Length - existing.Length;
            for (int i = 0; i < existing.Length; i++)
                if (!Equivalent(existing[i], updated[added + i]))
                    return ServiceReload.HistoryChanged;
            if (added > 0)
                changes.Add(scope, updated[added - 1].EffectiveFrom);
        }

        // The entire venue is released together. A new service on an existing venue also
        // changes its manifest. A schedule-only publication can keep every service edition.
        var previous = new Dictionary<(Guid Tenant, Guid Venue), long>();
        foreach (var (scope, editions) in before)
            previous.TryAdd((scope.Tenant, scope.Venue), editions[0].Rule.ScheduleRevision);
        bool advanced = false;
        foreach (var (scope, editions) in next)
        {
            if (!previous.TryGetValue((scope.Tenant, scope.Venue), out long current))
                continue;
            long target = editions[0].Rule.ScheduleRevision;
            if (target < current ||
                target == current && (changes.ContainsKey(scope) || !before.ContainsKey(scope)))
                return ServiceReload.RevisionConflict;
            advanced |= target > current;
        }

        lock (publication)
        {
            if (!ReferenceEquals(history, before))
                return ServiceReload.Conflict;
            if (!advanced && changes.Count == 0 && before.Count == next.Count)
                return ServiceReload.Unchanged;
            foreach (var (lease, entry) in pending)
            {
                var (scope, start) = entry;
                if (changes.TryGetValue(scope, out var from) && from <= start ||
                    lease.PublicationPinned && next[scope][0].Rule.ScheduleRevision != lease.Window.ExpectedPublication)
                    return ServiceReload.InUse;
            }
            history = next;
            return ServiceReload.Applied;
        }
    }

    private static bool Equivalent(Edition previous, Edition candidate)
    {
        var a = previous.Rule;
        var b = candidate.Rule;
        return previous.EffectiveFrom == candidate.EffectiveFrom && a.Version == b.Version &&
            a.Court == b.Court && a.Coach == b.Coach && a.Range == b.Range &&
            (a.Minutes is null ? b.Minutes is null : b.Minutes is not null && a.Minutes.SequenceEqual(b.Minutes));
    }

    // Selection and registration must observe one edition. A second confirmation of the same slot
    // has its own registration. PostgreSQL still decides the result of competing reservations.
    internal Confirmation? BeginConfirmation(VerifiedVenueCalendarContext context, BookingSelectionRequest request)
    {
        lock (publication)
        {
            if (Current(context, request) is not { } window)
                return null;
            var hold = new Confirmation(this, window);
            pending.Add(hold, (new(context.Session.Scope.TenantId, request.Venue, request.Service.ServiceId), window.Start));
            return hold;
        }
    }

    internal sealed class Confirmation(BookingServiceTimes owner, BookingWindow window) : IDisposable
    {
        internal BookingWindow Window { get; } = window;
        internal bool PublicationPinned { get; private set; }

        internal bool TryPinPublication()
        {
            lock (owner.publication)
            {
                if (!owner.pending.TryGetValue(this, out var entry) ||
                    owner.history[entry.Scope][0].Rule.ScheduleRevision != Window.ExpectedPublication)
                    return false;
                PublicationPinned = true;
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner.publication)
                owner.pending.Remove(this);
        }
    }
}
