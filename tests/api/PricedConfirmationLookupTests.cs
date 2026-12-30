using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    // Reject fallback to a plain receipt or a separate history read, even when the stores agree.
    private sealed class RecoveryReader(VerifiedVenueCalendarContext authorized, ConfirmBookingCommand expected,
        HistoricalServicePrice price) : IBookingConfirmationLookup, IServicePriceLookup
    {
        internal Action? Wait;
        internal int Calls;

        public ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
            ConfirmBookingCommand original, CancellationToken ct) => throw new InvalidOperationException();

        public ValueTask<HistoricalServicePrice?> ReadStoredPriceAsync(VerifiedVenueCalendarContext context,
            ConfirmBookingCommand original, CancellationToken ct) => throw new InvalidOperationException();

        public ValueTask<PricedConfirmationResult> LookupPricedAsync(VerifiedVenueCalendarContext context,
            ConfirmBookingCommand original, QuoteClaim accepted, CancellationToken ct)
        {
            Calls++;
            Wait?.Invoke();
            var phase = context != authorized ? ConfirmBookingPhase.PostWriteAccessDenied :
                original == expected ? ConfirmBookingPhase.Reconciled : ConfirmBookingPhase.ReceiptMismatch;
            return ValueTask.FromResult(PricedConfirmationResult.Match(Observed(phase), price, accepted));
        }
    }

    private static ConfirmationLookupResult Observed(ConfirmBookingPhase phase) =>
        ConfirmationLookupResult.From(new(new(ConfirmBookingStatus.Confirmed, Receipt), phase), Venue);

    private async Task<(RecoveryReader Reader, QuoteClaim Claim, HistoricalServicePrice Price)> StoredAsync()
    {
        var (prepared, view) = await PrepareAsync(Terms());
        var command = ServiceBooking.Command(prepared.Source.Offer.Window, First.Service, PriceKey);
        var fingerprint = (command with { PriceChecksum = prepared.Checksum }).Fingerprint();
        var price = PreparedServicePrice.FromReceipt(Context, command, fingerprint, prepared.Checksum, prepared.Payload);
        Assert.NotNull(price);
        return (new(Context, command, price), Claim(view), price);
    }

    [Fact]
    public async Task LostResponseReturnsOneExactPairAfterExpiryOrNothing()
    {
        var (reader, claim, price) = await StoredAsync();
        clock.Now = Deadline.AddDays(1);
        var recovery = new ServiceConfirmationLookup(calendar, reader);
        var shifted = First with { Start = First.Start.ToOffset(TimeSpan.FromHours(-5)) };
        var result = await recovery.LookupPricedAsync(Context, shifted, PriceKey, claim, default);
        Assert.Equal(ConfirmationLookupStatus.Confirmed, result.Status);
        Assert.Equal(Receipt, result.Receipt);
        Assert.Same(price, result.Price);
        Assert.Equal(1, reader.Calls);

        QuoteClaim[] changed =
        [
            default, claim with { QuoteId = Guid.NewGuid() }, claim with { MinorUnits = claim.MinorUnits + 1 },
            claim with { Currency = "xxx" }, claim with { Currency = null },
            claim with { Window = claim.Window with { Start = claim.Window.Start.AddTicks(-10) } },
            claim with { Window = claim.Window with { End = claim.Window.End.AddTicks(10) } }
        ];
        foreach (var other in changed)
            AssertNoPair(await recovery.LookupPricedAsync(Context, First, PriceKey, other, default));
        AssertNoPair(await recovery.LookupPricedAsync(Context, First, "different", claim, default));
        AssertNoPair(await recovery.LookupPricedAsync(Context, First with { Court = Guid.NewGuid() },
            PriceKey, claim, default));
        AssertNoPair(PricedConfirmationResult.Match(Observed(ConfirmBookingPhase.Reconciled), null, claim));
        foreach (var phase in new[] { ConfirmBookingPhase.StoreUnavailable, ConfirmBookingPhase.UnknownCommit,
                     ConfirmBookingPhase.MissingReceipt, ConfirmBookingPhase.Replayed, ConfirmBookingPhase.Committed })
            AssertNoPair(PricedConfirmationResult.Match(Observed(phase), price, claim));
    }

    [Fact]
    public async Task RecoveryChecksHistoryAndCurrentAuthorityWithoutFallingBack()
    {
        var (reader, claim, _) = await StoredAsync();
        var recovery = new ServiceConfirmationLookup(calendar, reader);
        const ConfirmationLookupStatus denied = ConfirmationLookupStatus.Unavailable;
        var foreign = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } };
        AssertNoPair(await recovery.LookupPricedAsync(foreign, First, PriceKey, claim, default), denied);
        AssertNoPair(await recovery.LookupPricedAsync(Context, First with { Minutes = 90 }, PriceKey, claim, default), denied);
        AssertNoPair(await recovery.LookupPricedAsync(Context, First, "", claim, default), denied);
        var legacy = new Lookup();
        AssertNoPair(await new ServiceConfirmationLookup(calendar, legacy)
            .LookupPricedAsync(Context, First, PriceKey, claim, default), denied);
        Assert.Equal(0, legacy.Calls);
        Assert.Equal(0, reader.Calls);
        var revoked = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        AssertNoPair(await recovery.LookupPricedAsync(revoked, First, PriceKey, claim, default), denied);
        Assert.Equal(1, reader.Calls);
        using var stop = new CancellationTokenSource();
        reader.Wait = stop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            recovery.LookupPricedAsync(Context, First, PriceKey, claim, stop.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            recovery.LookupPricedAsync(Context, First, PriceKey, claim, stop.Token).AsTask());
        Assert.Equal(2, reader.Calls);
    }

    private static void AssertNoPair(PricedConfirmationResult result,
        ConfirmationLookupStatus status = ConfirmationLookupStatus.Indeterminate)
    {
        Assert.Equal(status, result.Status);
        Assert.Null(result.Receipt);
        Assert.Null(result.Price);
    }
}
