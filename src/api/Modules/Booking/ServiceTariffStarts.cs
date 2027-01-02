using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// Staff comparison of base rates only. No discount, quote, hold or publication.
internal sealed record ServiceTariffStarts(long CurrentRevision, string Currency, IReadOnlyList<ServiceTariffStarts.Row> Rows)
{
    internal sealed record Row(ServiceSlot Slot, TariffResult Current, TariffResult Proposed);

    internal sealed class Reader(BookingServiceTimes calendar, IServiceStartReader availability)
    {
        internal ValueTask<ServiceTariffStarts?> ReadAsync(VerifiedVenueCalendarContext context,
            BookingSelectionRequest first, int count, int stepMinutes, ServicePriceTerms? terms,
            VenueTariffEditor editor, TariffOperator staff, VenueTariffEditor.Draft draft, CancellationToken ct) =>
            ReadAsync(context, new(first, count, stepMinutes, []), terms, editor, staff, draft, ct);

        internal async ValueTask<ServiceTariffStarts?> ReadAsync(VerifiedVenueCalendarContext context,
            ServiceStartSearch search, ServicePriceTerms? terms,
            VenueTariffEditor editor, TariffOperator staff, VenueTariffEditor.Draft draft, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var first = search.First;
            // The server selects terms for this service and pair of resources. A
            // matching amount or version id alone cannot associate a plan with them.
            if (staff.Session != context.Session || terms is null || !terms.Matches(context, first) ||
                !terms.Version.SameDefinition(draft.Before.Active) || draft.After.Active is not { } proposed ||
                ServiceStarts.Create(calendar, context, search) is not { } page ||
                editor.InspectDraft(staff, draft, page.First.Start) is not { } history)
                return null;

            // D5 checks route, session, venue permission and both resources in one
            // read-only transaction. No editor or publication lock spans this await.
            var slots = await availability.ReadStartsAsync(context, page, ct);
            ct.ThrowIfCancellationRequested();
            if (slots is null || slots.Length > page.Count)
                return null;

            var rows = new Row[slots.Length];
            int index = 0;
            for (int i = 0; i < slots.Length; ++i)
            {
                ct.ThrowIfCancellationRequested();
                var slot = slots[i];
                if (slot is null || slot.Zone != draft.ZoneId ||
                    !draft.MatchesLocalTime(slot.Start) || !draft.MatchesLocalTime(slot.End) ||
                    page.MatchNext(slot, ref index) is not { } game)
                    return null;
                var scope = terms.Scope.Tariff;
                rows[i] = new(slot,
                    TariffCalculator.Calculate(scope, terms.Version, new(game.Start, game.End)),
                    TariffCalculator.Calculate(scope, proposed, new(game.Start, game.End)));
            }

            // Even an empty page is a statement about one schedule and one draft.
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(history, editor.InspectDraft(staff, draft, page.First.Start)) ||
                !page.StillCurrent(calendar, context))
                return null;
            ct.ThrowIfCancellationRequested();
            return new(draft.Before.Revision, terms.Version.Currency, Array.AsReadOnly(rows));
        }
    }
}
