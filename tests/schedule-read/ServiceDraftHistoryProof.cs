using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Schedule.ReadProbe;

// The operator starts with a court/time or a booking number only. Independently
// compare both results to the confirmed choice that the test retained.
internal sealed class ServiceDraftHistoryProof(PostgresServiceBookingHistory history, Guid berlinBooking)
{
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

        var first = await Read(byTime);
        var second = await Read(byId);
        if (expected is null)
        {
            if (first is not null || second is not null)
                throw new ProofFailure("An unrelated tariff matched the West receipt without a tab.");
            return;
        }

        bool Exact(ServiceReceiptPreview? value) => value is { Receipt: var row, Rates: var rates } &&
            row.Booking == booking && row.Venue == selection.Venue && row.Court == selection.Court &&
            row.Coach == selection.Coach && row.Zone == draft.ZoneId && row.Currency == original.Displayed.Currency &&
            row.MinorUnits == original.Displayed.MinorUnits && original.Displayed.MatchesDisplay(row.Start, row.End) &&
            rates.History == expected.History && rates.CurrentRevision == expected.CurrentRevision &&
            rates.Currency == expected.Currency && Same(rates.Current, expected.Current) &&
            Same(rates.Proposed, expected.Proposed);

        if (!Exact(first) || !Exact(second) ||
            await Read(byTime with { Start = selection.Start.ToOffset(selection.Start.Offset == TimeSpan.Zero
                ? TimeSpan.FromHours(1) : TimeSpan.Zero) }) is not null ||
            await Read(byTime with { Start = selection.Start.AddMinutes(-1) }) is not null)
            throw new ProofFailure("Receipt time, rates or draft changed after losing the tab.");
        if (west is { } own && (await Read(byId with { Booking = berlinBooking }) is not null ||
            await Read(byTime with { Start = own.Morning }) is not null))
            throw new ProofFailure("A foreign or unpriced receipt produced a West tariff comparison.");

        static bool Same(TariffResult actual, TariffResult reference) =>
            actual.Status == TariffStatus.Priced && reference.Status == TariffStatus.Priced &&
            actual.Amount is { } amount && reference.Amount is { } target &&
            amount.Slices.SequenceEqual(target.Slices) && amount with { Slices = target.Slices } == target;
    }
}
