using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public void D5ColdStartCannotForgetVersionsUsedBeforeSuspension()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var pause = TariffPublication.Create(scope, 2, null)!;
        using var offline = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var booking = new ServiceBooking(calendar, offline, offline);
        var book = booking.LoadOfferBook(clock, [pause]);
        // A pause alone cannot prove that the ID in a resume is new.
        Assert.False(book?.TrySynchronize(TariffPublication.Create(scope, 3, terms.Version)!) == true);
        Assert.Null(book);
    }

    [Fact]
    public void D5DoesNotSkipAnUnseenVersionBetweenRevisions()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var first = TariffPublication.Create(scope, 1, terms.Version)!;
        using var offline = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var booking = new ServiceBooking(calendar, offline, offline);
        var book = booking.LoadOfferBook(clock, [first]);
        Assert.NotNull(book);
        Assert.False(book.TrySynchronize(TariffPublication.Create(scope, 3, null)!));
        Assert.True(book.TrySynchronize(TariffPublication.Create(scope, 2, null)!));
    }
}
