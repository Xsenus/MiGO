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
    public async Task RepeatedLocalHourRequiresBothDisplayedOffsetsEvenWhenInstantsMatch()
    {
        var instant = new DateTimeOffset(2044, 10, 30, 0, 30, 0, TimeSpan.Zero);
        var request = First with { Start = instant };
        source.RepeatedHour = true;
        source.Indices = [0];
        var terms = Terms();
        terms = terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(instant, instant.AddHours(1)), 1800)])! };
        var book = Book(terms);
        var page = await book.SearchAsync(Context, request, 1, 1, terms, Deadline, default);
        var view = Assert.Single(page!);
        Assert.Equal(view.Start.DateTime, view.End.DateTime);
        Assert.NotEqual(view.Start.Offset, view.End.Offset);
        var claim = Claim(view);
        var selected = request with { Start = view.Start };
        var stored = await book.PreparePriceAsync(Context, selected, terms, claim, PriceKey, default);
        Assert.NotNull(stored);
        var command = ServiceBooking.Command(stored.Source.Offer.Window, request.Service, PriceKey);
        var fingerprint = (command with { PriceChecksum = stored.Checksum }).Fingerprint();
        var price = PreparedServicePrice.FromReceipt(Context, command, fingerprint, stored.Checksum, stored.Payload);
        Assert.NotNull(price);
        var recovery = new ServiceConfirmationLookup(calendar, new RecoveryReader(Context, command, price));
        var issuer = new TariffSource([terms.Version], 2);
        Assert.True(issuer.TryPublish(terms.Scope.Tariff, 1,
            TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX", [new(claim.Window, 2400)])));
        var archive = issuer.Capture(terms.Scope.Tariff)!;
        ValueTask<ServiceTariffComparison?> Compare(QuoteClaim displayed) => ServiceTariffComparison.ReadAsync(
            recovery, Context, request, PriceKey, displayed, archive.Manifest, archive.Contents, default);
        QuoteClaim[] normalized =
        [
            claim with { Window = new(view.Start.ToOffset(view.End.Offset), view.End) },
            claim with { Window = new(view.Start, view.End.ToOffset(view.Start.Offset)) },
            claim with { Window = new(view.Start.ToUniversalTime(), view.End.ToUniversalTime()) }
        ];
        foreach (var other in normalized)
        {
            Assert.Equal(claim.Window, other.Window);
            Assert.Null(await book.CheckAsync(Context, selected, terms, other, default));
            AssertNoPair(await recovery.LookupPricedAsync(Context, request, PriceKey, other, default));
            Assert.Null(await Compare(other));
        }
        Assert.True(await Compare(claim) is { BaseMinorUnits: 1800, BookedMinorUnits: 1700,
            Later: [{ State: LaterRateState.Priced, BaseMinorUnits: 2400 }] });
        var result = await recovery.LookupPricedAsync(Context, request, PriceKey, claim, default);
        Assert.Equal(Receipt, result.Receipt);
        Assert.Same(price, result.Price);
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
