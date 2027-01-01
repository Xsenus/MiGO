using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Pricing;

// Trusted server inputs for one plan, never the body of a staff request.
internal sealed record VenueTariffAccess(TariffScope Scope, long Revision, TimeZoneInfo Zone,
    bool TenantActive, RoleAssignment[] Editors, bool AdminEdit = false, bool SameDay = false);

internal readonly record struct TariffOperator(StandSessionSelection Session, RoleScope SelectedVenue, StandRole Role);

// One shared editor for the plan. A new roster, policy or zone invalidates every pending draft.
internal sealed partial class VenueTariffEditor(TariffScope scope, TariffSource source, StandIdentityBoundary sessions,
    StandAuditJournal audit)
{
    private readonly Lock gate = new();
    private VenueTariffAccess? current;

    internal bool TryRefresh(VenueTariffAccess access)
    {
        if (!scope.Valid || access.Scope != scope || access.Revision < 1 ||
            access.Zone is null || access.Editors is null)
            return false;
        var snapshot = access with { Editors = [.. access.Editors] };
        lock (gate)
        {
            if (current is not null && snapshot.Revision <= current.Revision)
                return false;
            current = snapshot;
            return true;
        }
    }

    private bool Allows(VenueTariffAccess policy, TariffOperator staff)
    {
        var subject = staff.Session.Scope;
        if (subject.TenantId != scope.TenantId || !policy.TenantActive ||
            staff.Role == StandRole.VenueAdmin && !policy.AdminEdit)
            return false;
        // The current selection and the target are independent facts, even for a club-wide owner.
        var target = new RoleTarget(new(scope.TenantId, RoleScopeKind.Venue, scope.VenueId));
        var context = new RoleContext(staff.SelectedVenue, subject.AccountId, policy.TenantActive);
        return policy.Editors.Any(grant => grant.Role == staff.Role &&
            StandRolePolicy.Allows(context, grant, StandAction.ChangeTariff, target));
    }

    // Validate both wall readings, including the occurrence of a repeated hour.
    // The local date test is separate from the strict future-instant test in FutureTariff.
    private static bool ValidDates(VenueTariffAccess policy, FutureTariff edit, DateTimeOffset now,
        ScheduleWindow? historyWindow)
    {
        var zone = policy.Zone;
        try
        {
            var today = now.ToOffset(zone.GetUtcOffset(now)).Date;
            bool Allowed(ScheduleWindow window) =>
                (window.Start.Date > today || policy.SameDay && window.Start.Date == today) &&
                zone.GetUtcOffset(window.Start) == window.Start.Offset &&
                zone.GetUtcOffset(window.End) == window.End.Offset;
            // A request from history may start with an unchanged interval.
            if (historyWindow is { } range && (range.Start <= now || !Allowed(range))) return false;
            foreach (var window in edit.LocalWindows)
                if (!Allowed(window)) return false;
            return true;
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    internal Draft? Preview(TariffOperator staff, RateChange request) => PreviewRates(staff, [request]);

    internal Draft? PreviewRates(TariffOperator staff, ReadOnlySpan<RateChange> requests) =>
        PrepareRates(staff, requests, null);

    private Draft? PrepareRates(TariffOperator staff, ReadOnlySpan<RateChange> requests, ScheduleWindow? historyWindow)
    {
        VenueTariffAccess? policy;
        lock (gate) policy = current;
        if (policy is null || !Allows(policy, staff) ||
            !sessions.IsSessionCurrent(staff.Session) ||
            source.PreviewRates(scope, requests, sessions.Clock) is not { } edit)
            return null;

        lock (gate)
        {
            return sessions.TryUseCurrent(staff.Session, now =>
                ReferenceEquals(current, policy) && edit.StillFuture(now) && ValidDates(policy, edit, now, historyWindow))
                ? new Draft(policy, staff, edit, historyWindow) : null;
        }
    }

    // Replaying the same in-process draft returns its original publication. No new audit row.
    internal TariffPublication? Publish(TariffOperator staff, Draft draft)
    {
        lock (gate)
        {
            if (current is not { } policy || !draft.Matches(policy, staff) || !Allows(policy, staff))
                return null;
            return sessions.TryUseCurrent(staff.Session, now =>
                ReferenceEquals(current, policy) && draft.TryPublish(policy, source, audit, now))
                ? draft.After : null;
        }
    }

    // A comparison never reserves publication. For a page of free starts, the first
    // candidate must also be in the future according to the same trusted clock.
    internal IReadOnlyList<TariffPublication>? InspectDraft(TariffOperator staff, Draft draft,
        DateTimeOffset? firstStart = null) => InspectPending(staff, draft, firstStart, requireOriginalHead: true);

    private IReadOnlyList<TariffPublication>? InspectPending(TariffOperator staff, Draft draft,
        DateTimeOffset? firstStart, bool requireOriginalHead, Draft? preview = null)
    {
        lock (gate)
        {
            if (current is not { } policy || !draft.Matches(policy, staff) || !Allows(policy, staff))
                return null;
            IReadOnlyList<TariffPublication>? history = null;
            return sessions.TryUseCurrent(staff.Session, now =>
                ReferenceEquals(current, policy) && (firstStart is null || now < firstStart) &&
                draft.PendingAt(policy, now) &&
                (preview is null || preview.Matches(policy, staff) && preview.PendingAt(policy, now)) &&
                (history = source.TryReadLocalHistory(scope, requireOriginalHead ? draft.Before : null)) is not null)
                ? history : null;
        }
    }

    // Review is read-only. The author must explicitly publish the new preview.
    // InspectDraft and Publish continue to require the exact head of their own draft.
    internal TariffDraftReview? ReviewChanges(TariffOperator staff, Draft draft, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var entries = InspectPending(staff, draft, null, requireOriginalHead: false);
        if (entries is null ||
            TariffDraftReview.Check(draft, entries, requests => PrepareRates(staff, requests, draft.HistoryWindow), ct)
                is not { } review)
            return null;

        // The costly interval checks run outside the session and publisher locks.
        // A second publication, expired window or changed grant invalidates even a conflict report.
        if (!ReferenceEquals(entries, InspectPending(staff, draft, null, requireOriginalHead: false, review.Preview)))
            return null;
        ct.ThrowIfCancellationRequested();
        return review;
    }

    // Null means the choices could not be applied. A successful result without
    // a preview means the author explicitly kept every row as currently published.
    internal TariffDraftResolution? ResolveChanges(TariffOperator staff, TariffDraftReview review,
        ReadOnlySpan<TariffConflictDecision> decisions, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var draft = review.Original;
        var entries = InspectPending(staff, draft, null, requireOriginalHead: false);
        if (entries is null || review.Resolve(entries, decisions) is not { } requests) return null;
        Draft? preview = null;
        if (requests.Length > 0)
        {
            preview = PrepareRates(staff, requests, draft.HistoryWindow);
            if (preview is null || !ReferenceEquals(preview.Before, entries[^1])) return null;
        }
        if (!ReferenceEquals(entries, InspectPending(staff, draft, null, requireOriginalHead: false, preview)))
            return null;
        ct.ThrowIfCancellationRequested();
        return new(review.CurrentRevision, draft.Replacements.Count - requests.Length, preview);
    }

    // Reading a confirmed price does not require an editable future window. A paused
    // plan is still part of the journal. Never return the roster or a mutable draft.
    internal sealed record PublishedRates(TariffScope Scope, long PolicyRevision, string ZoneId,
        IReadOnlyList<TariffPublication> Entries);

    internal PublishedRates? InspectPublished(TariffOperator staff)
    {
        lock (gate)
        {
            if (current is not { } policy || !Allows(policy, staff)) return null;
            IReadOnlyList<TariffPublication>? history = null;
            return sessions.TryUseCurrent(staff.Session, _ =>
                ReferenceEquals(current, policy) &&
                (history = source.TryReadLocalHistory(scope)) is not null)
                ? new(scope, policy.Revision, policy.Zone.Id, history!) : null;
        }
    }

    internal sealed class Draft(VenueTariffAccess access, TariffOperator author, FutureTariff edit,
        ScheduleWindow? historyWindow)
    {
        private bool published;
        internal ScheduleWindow? HistoryWindow { get; } = historyWindow;
        internal TariffPublication Before => edit.Before;
        internal TariffPublication After => edit.After;
        internal string ZoneId => access.Zone.Id;
        internal bool MatchesLocalTime(DateTimeOffset time) => access.Zone.GetUtcOffset(time) == time.Offset;
        internal IReadOnlyList<HourlyRate> Replacements => edit.Replacements;
        internal IReadOnlyList<ScheduleWindow> LocalWindows => edit.LocalWindows;

        internal bool Matches(VenueTariffAccess policy, TariffOperator staff) =>
            ReferenceEquals(access, policy) && staff == author;

        internal bool PendingAt(VenueTariffAccess policy, DateTimeOffset now) =>
            !published && ReferenceEquals(access, policy) && edit.StillFuture(now) &&
            ValidDates(access, edit, now, HistoryWindow);

        internal bool TryPublish(VenueTariffAccess policy, TariffSource source, StandAuditJournal audit, DateTimeOffset now)
        {
            if (!ReferenceEquals(access, policy)) return false;
            if (published) return true;
            if (!PendingAt(policy, now)) return false;
            return published = audit.TryRecordTariffChange(access.Scope.TenantId, now,
                () => source.TryApplyRateAt(access.Scope, edit, now));
        }
    }
}
