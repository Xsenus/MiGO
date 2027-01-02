using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

internal interface IServicePriceLookup
{
    ValueTask<HistoricalServicePrice?> ReadStoredPriceAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, CancellationToken ct);

    ValueTask<PricedConfirmationResult> LookupPricedAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, QuoteClaim accepted, CancellationToken ct);
}

internal sealed partial class PostgresBookingConfirm : IServicePriceLookup, IServiceSelectionLookup
{
    // Separate read-only entry point. No calendar, live offer or confirmation command is created by the caller.
    async ValueTask<PricedConfirmationResult> IServiceSelectionLookup.LookupSelectionAsync(
        VerifiedVenueCalendarContext context, SubmittedServiceChoice choice, CancellationToken ct)
    {
        HistoricalServicePrice? price = null;
        var observed = await RunAsync(context, null, true, ct, null, readPrice: value => price = value, submitted: choice);
        ct.ThrowIfCancellationRequested();
        return PricedConfirmationResult.Match(ConfirmationLookupResult.From(observed, choice.Selection.Venue),
            price, choice.Displayed);
    }

    async ValueTask<HistoricalServicePrice?> IServicePriceLookup.ReadStoredPriceAsync(
        VerifiedVenueCalendarContext context, ConfirmBookingCommand original, CancellationToken ct) =>
        (await ReadStoredAsync(context, original, ct)).Price;

    async ValueTask<PricedConfirmationResult> IServicePriceLookup.LookupPricedAsync(
        VerifiedVenueCalendarContext context, ConfirmBookingCommand original, QuoteClaim accepted, CancellationToken ct)
    {
        var (lookup, price) = await ReadStoredAsync(context, original, ct);
        return PricedConfirmationResult.Match(lookup, price, accepted);
    }

    // Both values must come from one read-only transaction, including the final authority check.
    private async ValueTask<(ConfirmationLookupResult Lookup, HistoricalServicePrice? Price)> ReadStoredAsync(
        VerifiedVenueCalendarContext context, ConfirmBookingCommand original, CancellationToken ct)
    {
        HistoricalServicePrice? result = null;
        var observed = await RunAsync(context, original, true, ct, null, readPrice: value => result = value);
        ct.ThrowIfCancellationRequested();
        var lookup = ConfirmationLookupResult.From(observed, original.Venue);
        return (lookup, lookup.Status == ConfirmationLookupStatus.Confirmed ? result : null);
    }

    private static async Task<bool> InsertPriceAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, ServiceOfferBook.PriceConfirmation selection, ConfirmBookingReceipt receipt,
        CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            INSERT INTO migo_d5_availability.service_price
                (tenant_id,venue_id,principal_id,booking_id,snapshot_id,checksum,payload)
            VALUES (@tenant,@venue,@subject,@booking,@snapshot,@checksum,@payload)
            RETURNING checksum=@checksum AND payload=@payload AND booking_id=@booking AND snapshot_id=@snapshot
            """, c, tx);
        BindPrice(q, scope, receipt);
        q.Parameters.AddWithValue("checksum", selection.Command.PriceChecksum!);
        q.Parameters.AddWithValue("payload", selection.Payload);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<HistoricalServicePrice?> FindPriceAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        VerifiedVenueCalendarContext context, BookingSelection scope, ConfirmBookingCommand? command,
        SubmittedServiceChoice? submitted, Stored known, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT checksum,payload FROM migo_d5_availability.service_price
            WHERE tenant_id=@tenant AND venue_id=@venue AND principal_id=@subject
              AND booking_id=@booking AND snapshot_id=@snapshot
            """, c, tx);
        BindPrice(q, scope, known.Receipt);
        await using var row = await q.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        var checksum = row.GetString(0);
        var payload = row.GetString(1);
        return (command, submitted) switch
        {
            ({ } original, null) => PreparedServicePrice.FromReceipt(context, original, known.Fingerprint, checksum, payload),
            (null, { } choice) => PreparedServicePrice.FromChoice(context, choice, known.Fingerprint, checksum, payload),
            _ => null
        };
    }

    private static void BindPrice(NpgsqlCommand q, BookingSelection scope, ConfirmBookingReceipt receipt)
    {
        PostgresVenueAuthority.AddScope(q, scope);
        q.Parameters.AddWithValue("subject", scope.SubjectId);
        q.Parameters.AddWithValue("booking", receipt.Booking);
        q.Parameters.AddWithValue("snapshot", receipt.Snapshot);
    }
}
