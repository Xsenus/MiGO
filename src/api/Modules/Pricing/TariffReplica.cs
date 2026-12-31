namespace MiGO.Api.Modules.Pricing;

internal sealed partial class TariffSource
{
    // One long-lived reader for all books on this server. Only the server-side receiver
    // has the replica handle. A price archive or a call from a book cannot announce a head.
    internal sealed class Replica
    {
        private sealed class State
        {
            internal TariffManifest? Expected;
            internal TariffManifest? Installed;
            internal bool Conflict;
        }

        private readonly Dictionary<TariffScope, State> subscriptions = [];
        internal TariffSource Reader { get; } = new(Mode.Replica);

        private Replica() { }

        internal static Replica? Create(IReadOnlyList<TariffScope> authorized)
        {
            if (authorized.Count == 0) return null;
            var replica = new Replica();
            foreach (var scope in authorized)
                if (!scope.Valid || !replica.subscriptions.TryAdd(scope, new()))
                    return null;
            return replica;
        }

        // Announcements come from the trusted publication service, separately from the bytes.
        // As soon as a later head is known, no new offer or pin can use the previous revision.
        internal bool Announce(TariffScope? authorized, TariffManifest? next)
        {
            if (authorized is not { } scope || next is null || next.Scope != scope ||
                !TariffArchive.ValidManifest(next) || !subscriptions.TryGetValue(scope, out var state))
                return false;
            lock (Reader.gate)
            {
                if (state.Expected is { } known)
                {
                    if (next.Revision < known.Revision) return false;
                    if (next == known) return !state.Conflict;
                    // Two different announcements for one revision require a later, consistent history.
                    state.Conflict = next.Revision == known.Revision;
                }
                if (Reader.plans.TryGetValue(scope, out var plan)) plan.Withheld = true;
                if (state.Conflict) return false;
                state.Expected = next;
                return true;
            }
        }

        internal bool Install(TariffScope? authorized, ReadOnlySpan<byte> contents)
        {
            if (authorized is not { } scope || !subscriptions.TryGetValue(scope, out var state))
                return false;
            TariffManifest expected;
            TariffManifest? prior;
            lock (Reader.gate)
            {
                if (state.Conflict || state.Expected is not { } target) return false;
                expected = target;
                prior = state.Installed;
            }

            // Validate outside the booking lock. A valid snapshot for the same plan may still
            // belong to a different history. Check every previously installed revision as one prefix.
            if (TariffArchive.Restore(scope, expected, contents) is not { } history ||
                (prior is not null && prior != expected &&
                    TariffArchive.Encode(history.Publications.Take(prior.Revision).ToArray()).Manifest != prior))
                return false;

            lock (Reader.gate)
            {
                if (state.Conflict || state.Expected != expected) return false;
                if (state.Installed == expected) return true;
                if (state.Installed != prior || Reader.plans.GetValueOrDefault(scope) is { Committing: > 0 })
                    return false;
                Reader.plans[scope] = new(history.Publications[^1]);
                state.Installed = expected;
                return true;
            }
        }
    }
}
