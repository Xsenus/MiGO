using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// A read-only staff calculation for the original playing time. Only the historical
// amount includes the agreed discount. Neither comparison is an offer or a balance.
internal sealed record ServiceTariffPreview(ServiceTariffPreview.Agreed History, long CurrentRevision,
    string Currency, TariffResult Current, TariffResult Proposed)
{
    internal sealed record Agreed(long BookedRevision, string Currency, long BaseMinorUnits,
        long? DiscountMinorUnits, long BookedMinorUnits);

    internal static async ValueTask<ServiceTariffPreview?> ReadAsync(IServiceSelectionLookup lookup,
        VerifiedVenueCalendarContext context, SubmittedServiceChoice choice, VenueTariffEditor editor,
        TariffOperator staff, VenueTariffEditor.Draft draft, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!choice.Valid ||
            Pending.Begin(context, choice.Selection.Venue, editor, staff, draft) is not { } pending)
            return null;

        // A tariff assignment cannot read a receipt. The booking lookup verifies
        // access to this exact selection independently, without any editor lock.
        var result = await lookup.LookupSelectionAsync(context, choice, ct);
        ct.ThrowIfCancellationRequested();
        if (result is not { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } receipt, Price: { } price } ||
            price.QuoteId != choice.Displayed.QuoteId || price.MinorUnits != choice.Displayed.MinorUnits ||
            price.Currency != choice.Displayed.Currency || !choice.Displayed.MatchesDisplay(price.Start, price.End))
            return null;
        return pending.Finish(context, receipt.Venue, price, ct);
    }

    // Both receipt paths bind the same editor to a single D2 context before reading.
    // This captures an immutable revision, never an editor lock or a right to publish.
    internal sealed class Pending
    {
        private readonly VerifiedVenueCalendarContext actor;
        private readonly VenueTariffEditor editor;
        private readonly TariffOperator staff;
        private readonly VenueTariffEditor.Draft draft;
        private readonly IReadOnlyList<TariffPublication> entries;

        private Pending(VerifiedVenueCalendarContext actor, VenueTariffEditor editor, TariffOperator staff,
            VenueTariffEditor.Draft draft, IReadOnlyList<TariffPublication> entries) =>
            (this.actor, this.editor, this.staff, this.draft, this.entries) = (actor, editor, staff, draft, entries);

        internal static Pending? Begin(VerifiedVenueCalendarContext context, Guid venue, VenueTariffEditor editor,
            TariffOperator staff, VenueTariffEditor.Draft draft)
        {
            var scope = draft.Before.Scope;
            return staff.Session == context.Session && scope.TenantId == context.Session.Scope.TenantId &&
                scope.VenueId == venue && draft.Before.Active is not null && draft.After.Active is not null &&
                editor.InspectDraft(staff, draft) is { } entries
                ? new(context, editor, staff, draft, entries) : null;
        }

        internal ServiceTariffPreview? Finish(VerifiedVenueCalendarContext context, Guid venue,
            HistoricalServicePrice price, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var scope = draft.Before.Scope;
            if (context != actor || venue != scope.VenueId || price.Zone != draft.ZoneId ||
                ServiceTariffComparison.FindBooked(scope, price, entries, ct) is not { } booked)
                return null;
            var history = new Agreed(booked, price.Currency, price.BaseMinorUnits,
                price.DiscountMinorUnits, price.MinorUnits);
            var current = draft.Before.Active!;
            var before = TariffCalculator.Calculate(scope, current, new(price.Start, price.End));
            var after = TariffCalculator.Calculate(scope, draft.After.Active, new(price.Start, price.End));
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(entries, editor.InspectDraft(staff, draft))) return null;
            ct.ThrowIfCancellationRequested();
            return new(history, draft.Before.Revision, current.Currency, before, after);
        }
    }
}
