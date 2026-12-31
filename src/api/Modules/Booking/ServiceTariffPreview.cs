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
        var scope = draft.Before.Scope;
        if (!choice.Valid || staff.Session != context.Session || scope.TenantId != context.Session.Scope.TenantId ||
            scope.VenueId != choice.Selection.Venue || draft.Before.Active is not { } current ||
            draft.After.Active is not { } proposal || editor.InspectDraft(staff, draft) is not { } entries)
            return null;

        // A tariff assignment cannot read a receipt. The booking lookup verifies
        // access to this exact selection independently, without any editor lock.
        var result = await lookup.LookupSelectionAsync(context, choice, ct);
        ct.ThrowIfCancellationRequested();
        if (result is not { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } receipt, Price: { } price } ||
            receipt.Venue != scope.VenueId || price.Zone != draft.ZoneId ||
            price.QuoteId != choice.Displayed.QuoteId || price.MinorUnits != choice.Displayed.MinorUnits ||
            price.Currency != choice.Displayed.Currency || !choice.Displayed.MatchesDisplay(price.Start, price.End) ||
            ServiceTariffComparison.FindBooked(scope, price, entries, ct) is not { } booked)
            return null;

        var history = new Agreed(booked, price.Currency, price.BaseMinorUnits,
            price.DiscountMinorUnits, price.MinorUnits);
        var before = TariffCalculator.Calculate(scope, current, choice.Displayed.Window);
        var after = TariffCalculator.Calculate(scope, proposal, choice.Displayed.Window);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(entries, editor.InspectDraft(staff, draft))) return null;
        ct.ThrowIfCancellationRequested();
        return new(history, draft.Before.Revision, current.Currency, before, after);
    }
}
