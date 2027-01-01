using System.Text.Json;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private static JsonElement Displayed(ServiceLessonRead.Option option) =>
        JsonSerializer.SerializeToElement(new object[] {
            option.Quote, option.Start, option.End, option.Minutes, option.MinorUnits
        });

    [Fact]
    public async Task LessonPreparationKeepsTheOriginalLocalChoiceAndRequiresFreshAvailability()
    {
        const string key = "staff-lesson";
        var terms = Terms();
        var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
        var read = new ServiceLessonRead(Book(terms), clock, _ => plan);
        var empty = JsonSerializer.SerializeToElement(Array.Empty<int>());
        var page = await read.ReadAsync(Context, Venue, empty, default);
        var option = Assert.IsType<ServiceLessonRead.Reply>(page).Options[1];
        var selected = Displayed(option);
        var other = Context with { Session = new(Guid.NewGuid(), Context.Session.Scope) };
        var foreign = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } };
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, empty, key, default));
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, other, Venue, selected, key, default));
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, foreign, Venue, selected, key, default));
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Guid.NewGuid(), selected, key, default));
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, selected, "", default));
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue,
            Displayed(option with { MinorUnits = "1800" }), key, default));
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue,
            Displayed(option with { Quote = page!.Options[0].Quote }), key, default));
        Assert.Equal(0, source.Checks);

        Assert.NotNull(await read.ReadAsync(Context, Venue, selected, default));
        var pending = await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, selected, key, default);
        Assert.NotNull(pending);
        var local = Start.AddHours(1).ToOffset(TimeSpan.FromHours(1));
        var claim = new QuoteClaim(option.Quote, new(local, local.AddHours(1)), "XXX", 1700);
        Assert.Equal(ServiceChoiceDocument.Encode(new(First with { Start = local }, key, claim)), pending.LookupDocument);
        Assert.Equal(2, source.Checks);
        source.Decision = AvailabilityDecision.Occupied;
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, selected, key, default));
        source.Decision = AvailabilityDecision.Eligible;
        source.Wait = () => clock.Now = Deadline;
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, selected, key, default));
        Assert.Equal(4, source.Checks);
        Assert.Equal(1, source.Searches);
    }

    [Fact]
    public async Task StaffOffersStayOnTheIssuingDeviceAndKeepTheCourtAndVenueShown()
    {
        var terms = Terms();
        var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
        var active = plan;
        var book = Book(terms);
        var read = new ServiceLessonRead(book, clock, _ => active);
        var empty = JsonSerializer.SerializeToElement(Array.Empty<int>());
        var original = Guid.NewGuid();
        var other = Guid.NewGuid();
        Assert.Null(await read.ReadAsync(Context, Venue, empty, default, Guid.Empty));
        var page = await read.ReadAsync(Context, Venue, empty, default, original);
        var option = Assert.IsType<ServiceLessonRead.Reply>(page).Options[0];
        var displayed = Displayed(option);
        foreach (var view in new Guid?[] { other, null, Guid.Empty })
        {
            Assert.Null(await read.ReadAsync(Context, Venue, displayed, default, view));
            Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, displayed, "key", default, view));
        }
        foreach (var changed in new[] { plan with { Court = 2 }, plan with { Name = "Другая площадка" } })
        {
            active = changed;
            Assert.Null(await read.ReadAsync(Context, Venue, displayed, default, original));
            Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, displayed, "key", default, original));
        }
        active = plan;
        var local = Start.ToOffset(TimeSpan.FromHours(1));
        var claim = new QuoteClaim(option.Quote, new(local, local.AddHours(1)), "XXX", 1400);
        var request = First with { Start = local };
        Assert.Null(await book.PreparePriceAsync(Context, request, terms, claim, "key", default));
        Assert.Equal(0, source.Checks);
        var pending = await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, displayed, "key", default, original);
        Assert.NotNull(pending);
        Assert.Equal(ServiceChoiceDocument.Encode(new(request, "key", claim)), pending.LookupDocument);
        var prepared = await book.PreparePriceAsync(Context, request, terms, claim, "key", default, plan.ForView(original));
        Assert.NotNull(prepared);
        Assert.DoesNotContain(original.ToString("D"), prepared.Payload);
        Assert.DoesNotContain(original.ToString("N"), prepared.Payload);
        Assert.DoesNotContain(plan.Name, prepared.Payload);
    }

    [Fact]
    public async Task AnotherPageInTheSameBookCannotAcceptAnUnlistedStartOrZone()
    {
        var terms = Terms();
        var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
        var active = plan;
        var read = new ServiceLessonRead(Book(terms), clock, _ => active);
        var page = await read.ReadAsync(Context, Venue, JsonSerializer.SerializeToElement(Array.Empty<int>()), default);
        var displayed = Displayed(Assert.IsType<ServiceLessonRead.Reply>(page).Options[1]);
        foreach (var other in new[] {
            plan with { Search = new(First, 2, 30, []) },
            plan with { Search = new(First, 2, 45, []) },
            plan with { Zone = "UTC" }
        })
        {
            active = other;
            Assert.Null(await read.ReadAsync(Context, Venue, displayed, default));
            Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, displayed, "other", default));
        }
        active = plan;
        var copy = TariffVersion.Create(terms.Version.Scope, terms.Version.Id, "XXX", terms.Version.Rates)!;
        source.Wait = () => active = plan with { Terms = terms with { Version = copy } };
        Assert.NotNull(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, displayed, "copy", default));
        source.Wait = () => active = plan with { Court = 2 };
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, displayed, "moved", default));
        active = plan;
        using var cts = new CancellationTokenSource();
        source.Wait = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, displayed, "stop", cts.Token).AsTask());
    }

    [Fact]
    public async Task EqualPriceAndRepeatedHourDoNotAllowAnUnlistedDuration()
    {
        var instant = new DateTimeOffset(2044, 10, 30, 0, 15, 0, TimeSpan.Zero);
        var first = First with { Start = instant, Minutes = 90 };
        var flexible = BookingServiceTimes.Parse(Manifest.Replace("[60]", "[30,90]"))!;
        var terms = Terms();
        var edge = instant.AddMinutes(30);
        terms = terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(instant, edge), 1200), new(new(edge, instant.AddMinutes(90)), 0)])! };
        var book = new ServiceOfferBook(flexible, source, source, clock, [terms.Version]);
        source.Indices = [0, 1];
        source.Project = game => ServiceSlot.Project(game, "Europe/Berlin", 7200, game.End == edge ? 7200 : 3600)!;
        var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(first, 1, 1, [30]), terms);
        var read = new ServiceLessonRead(book, clock, _ => plan);
        var page = await read.ReadAsync(Context, Venue, JsonSerializer.SerializeToElement(Array.Empty<int>()), default);
        Assert.NotNull(page);
        var shorter = page.Options[0];
        var longer = page.Options[1];
        Assert.Equal(shorter.MinorUnits, longer.MinorUnits);
        Assert.NotNull(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, Displayed(shorter), "first", default));
        plan = plan with { Search = new(first, 1, 1, []) };
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, Displayed(shorter), "first", default));
        Assert.Null(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue,
            Displayed(longer with { Quote = shorter.Quote }), "second", default));
        Assert.NotNull(await ServiceLessonConfirmation.PrepareAsync(read, Context, Venue, Displayed(longer), "second", default));
    }
}
