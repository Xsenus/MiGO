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
        internal TariffSource Reader { get; }

        private Replica(TariffSource? publisher) => Reader = new(Mode.Replica, publisher);

        // Offline readers can compare snapshots but cannot issue or confirm offers. A writer
        // has a fixed set of plans and never depends on any replica or external callback.
        internal static Replica? Create(IReadOnlyList<TariffScope> authorized, TariffSource? publisher = null)
        {
            if (authorized.Count == 0 || publisher is not null && publisher.mode != Mode.Local) return null;
            var replica = new Replica(publisher);
            foreach (var scope in authorized)
                if (!scope.Valid || !replica.subscriptions.TryAdd(scope, new()) ||
                    publisher is not null && publisher.plans.GetValueOrDefault(scope)?.Journal is null)
                    return null;
            return replica;
        }

        // Explicit pull after a missed message. Do not fetch a plan outside the subscription.
        // The journal is append-only. A concurrent change can only advance the revision.
        internal bool Refresh(TariffScope? authorized)
        {
            if (authorized is not { } scope || !subscriptions.TryGetValue(scope, out var state) ||
                Reader.publisher is not { } writer)
                return false;
            lock (Reader.gate)
                if (!state.Conflict && Reader.plans.GetValueOrDefault(scope) is { Withheld: false } plan &&
                    ReferenceEquals(plan.Current, writer.Read(scope)))
                    return true;

            // All prior installations were checked against this same append-only writer.
            // A direct pull has no incoming bytes to decode or history to reconstruct.
            if (writer.Describe(scope) is not { } view || !Announce(scope, view.Manifest)) return false;
            TariffManifest? prior;
            lock (Reader.gate) prior = state.Installed;
            return Accept(scope, state, view.Manifest, prior, view.Head);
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

            var head = history.Publications[^1];
            if (Reader.publisher is { } publisher)
            {
                // Compare the entire journal once on install. Recheck the identity under the
                // reader lock in case the publisher advanced while the archive was encoded.
                if (publisher.Describe(scope) is not { } view || view.Head.Revision != expected.Revision ||
                    view.Manifest != expected)
                    return false;
                head = view.Head;
            }
            return Accept(scope, state, expected, prior, head);
        }

        private bool Accept(TariffScope scope, State state, TariffManifest expected, TariffManifest? prior,
            TariffPublication head)
        {
            lock (Reader.gate)
            {
                if (state.Conflict || state.Expected != expected ||
                    Reader.publisher is { } owner && !ReferenceEquals(owner.Read(scope), head))
                    return false;
                if (state.Installed == expected) return true;
                if (state.Installed != prior || Reader.plans.GetValueOrDefault(scope) is { Committing: > 0 })
                    return false;
                Reader.plans[scope] = new(head);
                state.Installed = expected;
                return true;
            }
        }
    }
}
