using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class ServicePriceOfferProof
{
    // Local transport check. The real handlers and D2 device checks use synthetic
    // assignments, two disjoint starts and memory-only receipts. No database or credentials required.
    private sealed class LocalLesson : IServiceStartReader, IBookingAvailability, IServiceSelectionLookup
    {
        internal sealed record Row(SubmittedServiceChoice Choice, HistoricalServicePrice Price, Guid Booking, Guid Snapshot);
        internal readonly ConcurrentDictionary<DateTimeOffset, Row> Receipts = new();

        public ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext actor,
            ServiceStarts page, CancellationToken ct) =>
            ValueTask.FromResult<ServiceSlot[]?>(Enumerable.Range(0, page.Count)
                .Where(i => !Receipts.ContainsKey(page[i].Start))
                .Select(i => ServiceSlot.Project(page[i], "UTC", 0, 0)!).ToArray());

        public ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext actor,
            BookingWindow window, CancellationToken ct) =>
            ValueTask.FromResult(Receipts.ContainsKey(window.Start) ? AvailabilityDecision.Occupied : AvailabilityDecision.Eligible);

        public ValueTask<PricedConfirmationResult> LookupSelectionAsync(VerifiedVenueCalendarContext actor,
            SubmittedServiceChoice submitted, CancellationToken ct)
        {
            if (!Receipts.TryGetValue(submitted.Selection.Start, out var saved) || submitted != saved.Choice)
                return ValueTask.FromResult(default(PricedConfirmationResult));
            var venue = submitted.Selection.Venue;
            var found = ConfirmationLookupResult.From(new(new(ConfirmBookingStatus.Confirmed,
                new(saved.Booking, saved.Snapshot, venue)), ConfirmBookingPhase.Reconciled), venue);
            return ValueTask.FromResult(PricedConfirmationResult.Match(found, saved.Price, submitted.Displayed));
        }
    }

    internal static async Task<int> CheckLocalOrderAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var tenant = Guid.NewGuid();
        var venue = Guid.NewGuid();
        var service = Guid.NewGuid();
        var version = Guid.NewGuid();
        var actor = new VerifiedVenueCalendarContext("fixture-b", new(Guid.NewGuid(), new(tenant, Guid.NewGuid())));
        var start = new DateTimeOffset(2044, 1, 15, 14, 5, 0, TimeSpan.Zero);
        var request = new BookingSelectionRequest(venue, new(service, version), Guid.NewGuid(), Guid.NewGuid(), start, 45);
        var calendar = BookingServiceTimes.Parse($$$"""
            [{"tenant":"{{{tenant}}}","venue":"{{{venue}}}","service":"{{{service}}}","version":"{{{version}}}",
              "scheduleRevision":1,"from":"2044-01-01T00:00:00Z","minutes":[30,45],"range":null,
              "court":{"beforeSeconds":300,"afterSeconds":600},"coach":{"beforeSeconds":120,"afterSeconds":180}}]
            """) ?? throw new ProofFailure("No test schedule.");
        var memory = new LocalLesson();
        var clock = new Clock(start.AddHours(-2));
        var fixture = new ServicePriceOfferProof(calendar, memory, request, Afternoon);
        var terms = fixture.Terms(actor, false);
        var tariff = TariffVersion.Create(terms.Scope.Tariff, Initial, "XXX",
            [new(new(start, start.AddMinutes(135)), 2600)]) ?? throw new ProofFailure("No test tariff.");
        terms = terms with { Version = tariff };
        var book = new ServiceOfferBook(calendar, memory, memory, clock, [terms.Version]);
        var plan = new ServiceLessonRead.Plan("Запад", "UTC", 1, new(request, 2, 90, [30]), terms);
        var reader = new ServiceLessonRead(book, clock, context => context == actor ? plan : null);
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var digest = StaffCodeVerifier.Digest(code);
        var staff = new HistoryStaffSessions.Assignment(actor, venue, "Администратор запада");
        var stamp = new PostgresVenueAuthority.VenueStamp(1, 1, Guid.NewGuid());
        var sessions = new HistoryStaffSessions(TimeProvider.System, id => id == digest ? staff : null,
            (_, _) => ValueTask.FromResult(new HistoryStaffSessions.Access(SessionVerification.Current, stamp)));
        static string Operation(Guid quote) => "local-west-" + quote.ToString("N");
        int calls = 0;
        var order = new ServiceLessonOrder(reader, sessions, actor, venue, Operation, memory, (pending, ticket, view, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            var selected = n == 1 ? request : request with { Start = start.AddMinutes(90), Minutes = 30 };
            var end = selected.Start.AddMinutes(selected.Minutes);
            long total = n == 1 ? 1800 : 1150;
            var expected = new SubmittedServiceChoice(selected, Operation(view.Quote),
                new(view.Quote, new(selected.Start, end), "XXX", total));
            var price = new HistoricalServicePrice(view.Quote, Afternoon, Initial, 1, clock.Now, clock.Now,
                clock.Now.AddMinutes(5), "UTC", selected.Start, end, "XXX", total + 150, 150, total,
                [new(new(selected.Start, end), 2600)]);
            if (n > 2 || ticket.Staff != staff || ServiceChoiceDocument.Encode(expected) != pending.LookupDocument ||
                !memory.Receipts.TryAdd(selected.Start, new(expected, price, Guid.NewGuid(), Guid.NewGuid())))
                throw new ProofFailure("Invalid local selection.");
            return Task.CompletedTask;
        });
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var app = StandReceiptHost.CreateReceiptProofHost();
        int requests = 0;
        app.Use(async (HttpContext http, RequestDelegate next) =>
        {
            var n = Interlocked.Increment(ref requests);
            try { await next(http); }
            finally { Console.WriteLine($"D5 local request {n}, HTTP {http.Response.StatusCode}."); }
        });
        HistoryStaffHost.Map(app, key, sessions, null, ct, reader, order);
        await app.StartAsync(ct);
        try
        {
            var api = StandReceiptHost.ReceiptProofAddress(app).Port;
            await ServiceHistoryWebProof.RunWebAsync(JsonSerializer.Serialize(new { api, key, code, multiple = true }), ct, order: true);
            if (calls != 2 || memory.Receipts.Values.Select(item => item.Choice.Key).Distinct().Count() != 2)
                throw new ProofFailure("Expected two independent local dispatches.");
            Console.WriteLine("D5 local lesson: Next.js and .NET recovered both discounted receipts after a new login.");
            return 0;
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
