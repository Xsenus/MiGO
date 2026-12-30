namespace MiGO.Api.Modules.Pricing;

// One instance per trusted publication stream in this process. It never keeps
// a reference to an offer book, account, session or pending database operation.
internal sealed class TariffSource
{
    private sealed class Plan(TariffPublication initial)
    {
        internal TariffPublication Current = initial;
        internal int Committing;
        internal readonly HashSet<Guid> Seen = initial.Active is { } version ? [version.Id] : [];
    }

    private readonly Dictionary<TariffScope, Plan> plans = [];
    private readonly bool replicated;
    private readonly Lock gate = new();

    // Local control starts at publication 1. A replica loaded at an arbitrary
    // revision cannot allocate a version ID on behalf of its upstream source.
    internal TariffSource(IReadOnlyList<TariffVersion> versions)
    {
        foreach (var version in versions)
            plans.Add(version.Scope, new(TariffPublication.Create(version.Scope, 1, version)!));
    }

    private TariffSource() => replicated = true;

    internal static TariffSource? FromPublications(IReadOnlyList<TariffPublication> publications)
    {
        var source = new TariffSource();
        foreach (var publication in publications)
            if (publication is null || !source.plans.TryAdd(publication.Scope, new(publication)))
                return null;
        return source;
    }

    // Only immutable server values leave the gate. No callback or I/O while locked.
    internal TariffPublication? Read(TariffScope scope)
    {
        lock (gate)
            return plans.GetValueOrDefault(scope)?.Current;
    }

    internal bool TryPublish(TariffScope scope, long expectedRevision, TariffVersion? next)
    {
        lock (gate)
        {
            if (replicated || !plans.TryGetValue(scope, out var plan) ||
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
            if (!replicated || !plans.TryGetValue(publication.Scope, out var plan) ||
                publication.Revision < plan.Current.Revision)
                return false;
            if (publication.Revision == plan.Current.Revision)
                return plan.Current.Active is { } current
                    ? current.SameDefinition(publication.Active) : publication.Active is null;
            return Apply(plan, publication);
        }
    }

    private static bool Apply(Plan plan, TariffPublication publication)
    {
        // A gap can contain a resume followed by another pause.
        if (plan.Committing != 0 ||
            (plan.Current.Active is null && publication.Active is null &&
                publication.Revision - plan.Current.Revision == 1) ||
            (publication.Active is { } next && !plan.Seen.Add(next.Id)))
            return false;
        plan.Current = publication;
        return true;
    }

    // Checking and retaining the exact price must be one operation relative to
    // publication. The returned guard can be released on a different thread.
    internal IDisposable? TryPin(TariffVersion version)
    {
        lock (gate)
        {
            if (!plans.TryGetValue(version.Scope, out var plan) ||
                !version.SameDefinition(plan.Current.Active))
                return null;
            plan.Committing++;
            return new Pin(this, plan);
        }
    }

    private sealed class Pin(TariffSource source, Plan plan) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            lock (source.gate)
            {
                if (disposed) return;
                disposed = true;
                plan.Committing--;
            }
        }
    }
}
