using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

internal interface IServicePriceLookup
{
    ValueTask<HistoricalServicePrice?> ReadStoredPriceAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, CancellationToken ct);
}

internal sealed partial class PostgresBookingConfirm : IServicePriceLookup
{
    // Only the read-only path can request a document without knowing its original checksum.
    // RunAsync validates the receipt, rechecks authority after the last wait and commits before returning it.
    async ValueTask<HistoricalServicePrice?> IServicePriceLookup.ReadStoredPriceAsync(
        VerifiedVenueCalendarContext context, ConfirmBookingCommand original, CancellationToken ct)
    {
        HistoricalServicePrice? result = null;
        var observed = await RunAsync(context, original, true, ct, null, readPrice: value => result = value);
        ct.ThrowIfCancellationRequested();
        return observed.Phase == ConfirmBookingPhase.Reconciled ? result : null;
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
        VerifiedVenueCalendarContext context, BookingSelection scope, ConfirmBookingCommand command,
        Stored known, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT checksum,payload FROM migo_d5_availability.service_price
            WHERE tenant_id=@tenant AND venue_id=@venue AND principal_id=@subject
              AND booking_id=@booking AND snapshot_id=@snapshot
            """, c, tx);
        BindPrice(q, scope, known.Receipt);
        await using var row = await q.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)
            ? PreparedServicePrice.FromReceipt(context, command, known.Fingerprint, row.GetString(0), row.GetString(1))
            : null;
    }

    private static void BindPrice(NpgsqlCommand q, BookingSelection scope, ConfirmBookingReceipt receipt)
    {
        PostgresVenueAuthority.AddScope(q, scope);
        q.Parameters.AddWithValue("subject", scope.SubjectId);
        q.Parameters.AddWithValue("booking", receipt.Booking);
        q.Parameters.AddWithValue("snapshot", receipt.Snapshot);
    }
}
