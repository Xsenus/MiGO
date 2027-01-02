using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Schedule.ReadProbe;

// The operator starts with a court/time or a booking number only. Independently
// compare both results to the confirmed choice that the test retained.
internal sealed class ServiceDraftHistoryProof(PostgresServiceBookingHistory history, Guid berlinBooking,
    Guid? unpricedWest = null)
{
    internal async Task CheckPausedAsync(VerifiedVenueCalendarContext actor, VerifiedVenueCalendarContext other,
        VenueTariffEditor editor, TariffOperator staff, SubmittedServiceChoice original, CancellationToken ct)
    {
        var choice = original.Selection;
        var byTime = new ServiceHistoryQuery(choice.Venue, null, choice.Court, choice.Start);
        var byId = new ServiceHistoryQuery(choice.Venue, berlinBooking, null, null);
        var receipt = await history.FindAsync(actor, byId, ct);
        foreach (var query in new[] { byTime, byId })
        {
            if (await history.CompareAsync(actor, query, editor, staff, ct) is not
                {
                    Receipt: { MinorUnits: 1100 } found,
                    Rates: { BookedRevision: 1, BaseMinorUnits: 1100, DiscountMinorUnits: null,
                        BookedMinorUnits: 1100, Later: [
                            { Revision: 2, State: LaterRateState.Priced, BaseMinorUnits: 1300 },
                            { Revision: 3, State: LaterRateState.Priced, BaseMinorUnits: 1400 },
                            { Revision: 4, State: LaterRateState.Paused, BaseMinorUnits: null }] }
                } || found != receipt || await history.CompareAsync(other, query, editor, staff, ct) is not null)
                throw new ProofFailure("Published history lost a rate, a pause or the receipt boundary.");
        }
        if (await history.CompareAsync(actor, byTime with { Start = choice.Start.AddMinutes(-1) },
                editor, staff, ct) is not null || await history.FindAsync(actor, byTime, ct) != receipt)
            throw new ProofFailure("A preparation interval matched a receipt or the receipt changed.");
    }

    internal async Task CheckAsync(VerifiedVenueCalendarContext actor, VenueTariffEditor editor,
        TariffOperator staff, VenueTariffEditor.Draft draft, SubmittedServiceChoice original,
        ServiceTariffPreview? expected, CancellationToken ct, (Guid Booking, DateTimeOffset Morning)? west = null)
    {
        var selection = original.Selection;
        var booking = west?.Booking ?? berlinBooking;
        var byTime = new ServiceHistoryQuery(selection.Venue, null, selection.Court, selection.Start);
        var byId = new ServiceHistoryQuery(selection.Venue, booking, null, null);
        ValueTask<ServiceReceiptPreview?> Read(ServiceHistoryQuery query) =>
            history.PreviewAsync(actor, query, editor, staff, draft, ct);

        bool Original(ServiceHistoryEntry row) =>
            row.Booking == booking && row.Venue == selection.Venue && row.Court == selection.Court &&
            row.Coach == selection.Coach && row.Zone == draft.ZoneId && row.Currency == original.Displayed.Currency &&
            row.MinorUnits == original.Displayed.MinorUnits && original.Displayed.MatchesDisplay(row.Start, row.End);

        if (await history.FindAsync(actor, byId, ct) is not { } before || !Original(before))
            throw new ProofFailure("Missing original receipt before draft comparison.");
        var first = await Read(byTime);
        var second = await Read(byId);
        if (west is not null)
        {
            foreach (var query in new[] { byTime, byId })
            {
                var published = await history.CompareAsync(actor, query, editor, staff, ct);
                if (expected is null ? published is not null :
                    published is not { Rates: { BookedRevision: 1, BaseMinorUnits: 1950,
                        DiscountMinorUnits: 150, BookedMinorUnits: 1800, Later.Count: 0 } } ||
                        published.Receipt != before)
                    throw new ProofFailure("West lost the deduction or selected an unrelated plan.");
            }
        }
        if (west is { } own && (unpricedWest is not Guid legacy || legacy == booking ||
            await Read(byId with { Booking = berlinBooking }) is not null ||
            await Read(byId with { Booking = legacy }) is not null ||
            await history.CompareAsync(actor, byId with { Booking = legacy }, editor, staff, ct) is not null ||
            await history.CompareAsync(actor, byId with { Booking = berlinBooking }, editor, staff, ct) is not null ||
            await Read(byTime with { Start = own.Morning }) is not null))
            throw new ProofFailure("A foreign or unpriced receipt produced a West tariff comparison.");
        if (await history.FindAsync(actor, byId, ct) is not { } after || after != before || !Original(after))
            throw new ProofFailure("Draft checks changed the ordinary receipt.");
        if (expected is null)
        {
            if (first is not null || second is not null)
                throw new ProofFailure("An unrelated tariff matched the West receipt without a tab.");
            return;
        }

        bool Exact(ServiceReceiptPreview? value) => value is { Receipt: var row, Rates: var rates } &&
            Original(row) &&
            rates.History == expected.History && rates.CurrentRevision == expected.CurrentRevision &&
            rates.Currency == expected.Currency && Same(rates.Current, expected.Current) &&
            Same(rates.Proposed, expected.Proposed);

        if (!Exact(first) || !Exact(second) ||
            await Read(byTime with { Start = selection.Start.ToOffset(selection.Start.Offset == TimeSpan.Zero
                ? TimeSpan.FromHours(1) : TimeSpan.Zero) }) is not null ||
            await Read(byTime with { Start = selection.Start.AddMinutes(-1) }) is not null)
            throw new ProofFailure("Receipt time, rates or draft changed after losing the tab.");

        static bool Same(TariffResult actual, TariffResult reference) =>
            actual.Status == TariffStatus.Priced && reference.Status == TariffStatus.Priced &&
            actual.Amount is { } amount && reference.Amount is { } target &&
            amount.Slices.SequenceEqual(target.Slices) && amount with { Slices = target.Slices } == target;
    }
}
