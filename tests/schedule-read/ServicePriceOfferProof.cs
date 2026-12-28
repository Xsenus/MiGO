using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Schedule.ReadProbe;

internal sealed class ServicePriceOfferProof(BookingServiceTimes calendar, IBookingAvailability gate,
    BookingSelectionRequest choice)
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private readonly ServicePriceOffer.Reader reader = new(calendar, gate, new Clock(choice.Start.AddHours(-2)));
    private readonly DateTimeOffset deadline = choice.Start.AddHours(-1);

    internal async ValueTask<long?> PreviewAsync(VerifiedVenueCalendarContext context, CancellationToken ct) =>
        (await reader.IssueAsync(context, choice, Terms(context, true), deadline, ct))?.Price.MinorUnits;

    internal async Task<(ServicePriceOffer A, ServicePriceOffer B)> BeforeAsync(VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, CancellationToken ct)
    {
        var planA = Terms(a, true);
        var planB = Terms(b, false);
        var left = await reader.IssueAsync(a, choice, planA, deadline, ct);
        var right = await reader.IssueAsync(b, choice, planB, deadline, ct);
        if (left is not { Price.MinorUnits: 1100, Price.BasePrice.Slices.Count: 2 } ||
            right is not { Price.MinorUnits: 1800, Price.BasePrice.Slices.Count: 1 } ||
            left.Price.Id == right.Price.Id || left.Price.Window != right.Price.Window ||
            left.Price.Window.End - left.Price.Window.Start != TimeSpan.FromMinutes(45) ||
            await reader.CheckAsync(a, choice, planA, left, Claim(left), ct) != left ||
            await reader.CheckAsync(b, choice, planB, left, Claim(left), ct) is not null ||
            await reader.CheckAsync(a, choice, planA, left, Claim(right), ct) is not null ||
            await reader.IssueAsync(a with { RegisteredPublicId = b.RegisteredPublicId },
                choice, planA, deadline, ct) is not null ||
            await reader.CheckAsync(a with { Session = a.Session with { SessionId = b.Session.SessionId } },
                choice, planA, left, Claim(left), ct) is not null ||
            await reader.IssueAsync(b, choice, planA, deadline, ct) is not null)
            throw new ProofFailure("Service offer scope, pricing or claim mismatch.");
        return (left, right);
    }

    internal async Task AfterAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        (ServicePriceOffer A, ServicePriceOffer B) offers, CancellationToken ct)
    {
        if (await reader.CheckAsync(a, choice, Terms(a, true), offers.A, Claim(offers.A), ct) is not null ||
            await reader.IssueAsync(a, choice, Terms(a, true), deadline, ct) is not null ||
            await reader.CheckAsync(b, choice, Terms(b, false), offers.B, Claim(offers.B), ct) != offers.B ||
            offers.A.Price.MinorUnits != 1100)
            throw new ProofFailure("A quote must not reserve resources, follow another club or be overwritten.");
        Console.WriteLine("D5 service offers: 45 play minutes, A 1100, B 1800, foreign claim denied, occupied A declined, B still eligible, no write.");
    }

    private static QuoteClaim Claim(ServicePriceOffer offer) =>
        new(offer.Price.Id, offer.Price.Window, offer.Price.Currency, offer.Price.MinorUnits);

    private ServicePriceTerms Terms(VerifiedVenueCalendarContext context, bool split)
    {
        var session = context.Session.Scope;
        var scope = new TariffScope(session.TenantId, choice.Venue, Guid.Parse("40000000-0000-0000-0000-000000000024"));
        var start = choice.Start;
        var edge = start.AddMinutes(25);
        var end = start.AddMinutes(45);
        // No rates exist for either preparation interval. Charging them would make both offers unavailable.
        HourlyRate[] rates = split
            ? [new(new(start, edge), 1200), new(new(edge, end), 1800)]
            : [new(new(start, end), 2400)];
        var tariff = TariffVersion.Create(scope, Guid.Parse("40000000-0000-0000-0000-000000000025"), "XXX", rates)
            ?? throw new ProofFailure("Invalid fixture tariff.");
        return new(new(scope, session.AccountId), choice.Service, choice.Court, choice.Coach, tariff);
    }
}
