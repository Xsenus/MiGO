namespace MiGO.Api.Modules.Pricing;

// One instance per trusted publication stream in this process. It never keeps
// a reference to an offer book, account, session or pending database operation.
internal sealed partial class TariffSource
{
    private sealed class Plan(TariffPublication initial, int capacity = 0)
    {
        internal TariffPublication Current = initial;
        internal int Committing;
        internal bool Withheld;
        internal JournalView? View;
        internal readonly HashSet<Guid> Seen = initial.Active is { } version ? [version.Id] : [];
        internal readonly List<TariffPublication>? Journal = capacity == 0 ? null : new(capacity) { initial };
    }

    private enum Mode { Local, Snapshot, History, Archive, Replica }

    // Share immutable entries and their manifest. Never cache or expose the
    // mutable bytes handed out by Capture.
    private sealed class JournalView(TariffPublication[] entries)
    {
        internal TariffPublication Head { get; } = entries[^1];
        internal IReadOnlyList<TariffPublication> Entries { get; } = Array.AsReadOnly(entries);
        private readonly Lazy<TariffManifest> manifest = new(() => TariffArchive.Encode(entries).Manifest);
        internal TariffManifest Manifest => manifest.Value;
    }

    private readonly Dictionary<TariffScope, Plan> plans = [];
    private readonly Mode mode;
    private readonly TariffSource? publisher;
    private readonly Lock gate = new();
    internal bool CanOpenBooking => mode is Mode.Local or Mode.History || publisher is not null;
    internal bool MatchesOffer(TariffVersion version) =>
        (CanOpenBooking || mode == Mode.Snapshot) && version.SameDefinition(Read(version.Scope)?.Active);

    // Local control starts at publication 1. A replica loaded at an arbitrary
    // revision cannot allocate a version ID on behalf of its upstream source.
    internal TariffSource(IReadOnlyList<TariffVersion> versions, int archiveCapacity = 0)
    {
        if (archiveCapacity is < 0 or > TariffArchive.MaxRevisions)
            throw new ArgumentOutOfRangeException(nameof(archiveCapacity));
        foreach (var version in versions)
            plans.Add(version.Scope, new(TariffPublication.Create(version.Scope, 1, version)!, archiveCapacity));
    }

    private TariffSource(Mode mode, TariffSource? publisher = null) =>
        (this.mode, this.publisher) = (mode, publisher);

    // A latest-only snapshot supports previews. It cannot certify older version IDs for D5.
    internal static TariffSource? FromPublications(IReadOnlyList<TariffPublication> publications)
    {
        var source = new TariffSource(Mode.Snapshot);
        foreach (var publication in publications)
            if (publication is null || !source.plans.TryAdd(publication.Scope, new(publication)))
                return null;
        return source;
    }

    // The source supplies each latest publication separately from its predecessors.
    // A truncated stream must not turn its last surviving price into the current one.
    internal static TariffSource? FromHistory(IReadOnlyList<TariffPublication> heads,
        IReadOnlyList<TariffPublication> previous) => Load(heads, previous, Mode.History);

    internal static TariffSource? FromArchive(TariffPublication head, TariffPublication[] previous) =>
        Load([head], previous, Mode.Archive);

    private static TariffSource? Load(IReadOnlyList<TariffPublication> heads,
        IReadOnlyList<TariffPublication> previous, Mode mode)
    {
        var source = new TariffSource(mode);
        var expected = new Dictionary<TariffScope, TariffPublication>();
        foreach (var head in heads)
            if (head is null || !expected.TryAdd(head.Scope, head))
                return null;
        if (expected.Count == 0)
            return null;
        foreach (var publication in previous)
            if (publication is null || !expected.ContainsKey(publication.Scope) || !Append(publication))
                return null;
        foreach (var head in expected.Values)
            if (!Append(head))
                return null;
        return source;

        // The new source is private until all plans pass. Retain the identifiers, not old rate arrays.
        bool Append(TariffPublication publication)
        {
            if (source.plans.TryGetValue(publication.Scope, out var plan))
                return publication.Revision - 1 == plan.Current.Revision && Apply(plan, publication);
            return publication.Revision == 1 && source.plans.TryAdd(publication.Scope, new(publication));
        }
    }

    // Only immutable server values leave the gate. No callback or I/O while locked.
    internal TariffPublication? Read(TariffScope scope)
    {
        lock (gate)
        {
            if (plans.GetValueOrDefault(scope) is not { Withheld: false } plan) return null;
            // A connected reader retains the exact immutable publication accepted by the writer.
            // If delivery is late, do not release an old offer or switch it to the new price.
            return publisher is null || ReferenceEquals(publisher.Read(scope), plan.Current) ? plan.Current : null;
        }
    }

    // The trusted server selects one plan. Copy immutable references at the same instant
    // as the head. Serialization must never block a booking or run inside a staff lock.
    internal TariffArchive? Capture(TariffScope? authorized)
    {
        TariffPublication[] entries;
        lock (gate)
        {
            if (authorized is not { Valid: true } scope || plans.GetValueOrDefault(scope)?.Journal is not { } journal)
                return null;
            entries = [.. journal];
        }
        return TariffArchive.Encode(entries);
    }

    // Take the immutable references under the gate. The first reader computes the manifest
    // outside all publication and booking locks. Concurrent readers share that computation.
    private JournalView? Describe(TariffScope scope)
    {
        lock (gate) return DescribeLocked(scope);
    }

    private JournalView? DescribeLocked(TariffScope scope)
    {
        if (plans.GetValueOrDefault(scope) is not { Journal: { } journal } plan) return null;
        if (!ReferenceEquals(plan.View?.Head, plan.Current))
            plan.View = new([.. journal]);
        return plan.View;
    }

    // Called under a staff session check. Never wait here or encode an archive.
    internal IReadOnlyList<TariffPublication>? TryReadLocalHistory(TariffScope scope, TariffPublication? expected = null)
    {
        if (mode != Mode.Local || !gate.TryEnter()) return null;
        try
        {
            var view = DescribeLocked(scope);
            return expected is null || ReferenceEquals(view?.Head, expected) ? view?.Entries : null;
        }
        finally { gate.Exit(); }
    }

    internal FutureTariff? PreviewRate(TariffScope? authorized, RateChange request, TimeProvider clock) =>
        PreviewRates(authorized, [request], clock);

    internal FutureTariff? PreviewRates(TariffScope? authorized, ReadOnlySpan<RateChange> requests, TimeProvider clock) =>
        mode == Mode.Local && authorized is { Valid: true } scope &&
        Read(scope) is { } before ? FutureTariff.Prepare(before, requests, clock) : null;

    // Sample the trusted clock outside the gate. Do not queue behind another change
    // after that sample. The caller can retry while the original plan is current.
    internal bool TryApplyRate(TariffScope? authorized, FutureTariff edit) =>
        TryApplyRateAt(authorized, edit, edit.Clock.GetUtcNow());

    // The staff path samples once under the session lock, then takes only nonblocking locks.
    internal bool TryApplyRateAt(TariffScope? authorized, FutureTariff edit, DateTimeOffset now)
    {
        if (mode != Mode.Local || authorized is not { Valid: true } scope || edit.Before.Scope != scope ||
            !edit.StillFuture(now) || !gate.TryEnter())
            return false;
        try
        {
            return plans.TryGetValue(scope, out var plan) && ReferenceEquals(plan.Current, edit.Before) &&
                Apply(plan, edit.After);
        }
        finally { gate.Exit(); }
    }

    internal bool TryPublish(TariffScope scope, long expectedRevision, TariffVersion? next)
    {
        lock (gate)
        {
            if (mode != Mode.Local || !plans.TryGetValue(scope, out var plan) ||
                plan.Current.Revision != expectedRevision || expectedRevision == long.MaxValue ||
                TariffPublication.Create(scope, expectedRevision + 1, next) is not { } publication)
                return false;
            return Apply(plan, publication);
        }
    }

    internal bool TrySynchronize(TariffPublication publication)
    {
        lock (gate)
        {
            if (mode is Mode.Local or Mode.Replica || !plans.TryGetValue(publication.Scope, out var plan) ||
                publication.Revision < plan.Current.Revision)
                return false;
            if (publication.Revision == plan.Current.Revision)
                return plan.Current.Active is { } current
                    ? current.SameDefinition(publication.Active) : publication.Active is null;
            return (mode == Mode.Snapshot || publication.Revision - 1 == plan.Current.Revision) &&
                Apply(plan, publication);
        }
    }

    // Validate missed publications without exposing intermediate prices or consuming
    // any IDs on failure. Only the final compare and installation need the plan lock.
    internal bool TryCatchUp(TariffPublication head, IReadOnlyList<TariffPublication> missed)
    {
        if (mode is not (Mode.History or Mode.Archive) || head is null)
            return false;
        if (missed.Count == 0)
            return TrySynchronize(head);
        if (Read(head.Scope) is not { } before)
            return false;
        var ids = new HashSet<Guid>();
        var last = before;
        foreach (var publication in missed)
            if (!Advance(publication))
                return false;
        if (!Advance(head))
            return false;

        lock (gate)
        {
            var plan = plans[head.Scope];
            if (plan.Current != before || plan.Committing != 0 || plan.Seen.Overlaps(ids))
                return false;
            plan.Seen.UnionWith(ids);
            plan.Current = head;
            return true;
        }

        bool Advance(TariffPublication publication)
        {
            if (publication is null || publication.Scope != head.Scope ||
                publication.Revision - 1 != last.Revision ||
                (publication.Active is { } active ? !ids.Add(active.Id) : last.Active is null))
                return false;
            last = publication;
            return true;
        }
    }

    private static bool Apply(Plan plan, TariffPublication publication)
    {
        // A gap can contain a resume followed by another pause.
        if (plan.Committing != 0 || (plan.Journal is { } journal && journal.Count == journal.Capacity) ||
            (plan.Current.Active is null && publication.Active is null &&
                publication.Revision - plan.Current.Revision == 1) ||
            (publication.Active is { } next && !plan.Seen.Add(next.Id)))
            return false;
        plan.Journal?.Add(publication);
        plan.Current = publication;
        return true;
    }

    // Checking and retaining the exact price must be one operation relative to
    // publication. The returned guard can be released on a different thread.
    internal IDisposable? TryPin(TariffVersion version) => TryPin(version, null);

    // Lock order is always book -> replica -> local publisher. Publishers never call back.
    // A pin, not a held lock, spans the database commit.
    private IDisposable? TryPin(TariffVersion version, TariffPublication? expected)
    {
        lock (gate)
        {
            if (mode == Mode.Archive || (mode == Mode.Replica && publisher is null) ||
                !plans.TryGetValue(version.Scope, out var plan) || plan.Withheld ||
                (expected is not null && !ReferenceEquals(expected, plan.Current)) ||
                !version.SameDefinition(plan.Current.Active))
                return null;
            var upstream = publisher?.TryPin(version, plan.Current);
            if (publisher is not null && upstream is null) return null;
            plan.Committing++;
            return new Pin(this, plan, upstream);
        }
    }

    private sealed class Pin(TariffSource source, Plan plan, IDisposable? upstream) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            lock (source.gate)
            {
                if (disposed) return;
                disposed = true;
                plan.Committing--;
                upstream?.Dispose();
            }
        }
    }
}
