using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task IndependentSnapshotsCannotStopTheOldBookWhenTheNextArchiveIsLate()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var writer = new TariffSource([terms.Version], 2);
        var original = writer.Capture(scope)!;
        var current = TariffArchive.Restore(scope, original.Manifest, original.Contents)!.Reader;
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, current);
        var (_, request, prepared) = await ReadyAsync(terms, book);
        using var waiting = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(waiting);
        Assert.True(writer.TryPublish(scope, 1, null));
        var stopped = writer.Capture(scope)!;
        Assert.Null(TariffArchive.Restore(scope, stopped.Manifest, original.Contents));
        Assert.Null(TariffArchive.Restore(scope, stopped.Manifest, stopped.Contents)!.Reader.Read(scope)!.Active);
        // Installing an independent reader has no effect on an existing book.
        Assert.True(waiting.Current());
        Assert.True(waiting.Seal());
    }
}
