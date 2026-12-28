using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal sealed class ServiceBookingProof
{
    private static readonly Guid Service = Guid.Parse("40000000-0000-0000-0000-000000000021");
    private static readonly Guid Initial = Guid.Parse("40000000-0000-0000-0000-000000000022");
    private static readonly Guid Changed = Guid.Parse("40000000-0000-0000-0000-000000000023");
    private const string Key = "fixture-d5-confirmed";
    private readonly BookingSelectionRequest choice;
    private readonly BookingServiceTimes calendar;
    private readonly string replacement;
    private readonly ServiceBooking booking;
    private readonly ServiceBooking lagging;
    private readonly BookingSelectionRequest afternoon;
    private readonly ServicePriceOfferProof currentOffers;
    private readonly ServicePriceOfferProof laggingOffers;
    private readonly ServiceConfirmationLookup recovery;

    internal ServicePriceOfferProof Offers { get; }

    internal ServiceBookingProof(NpgsqlDataSource resolver, NpgsqlDataSource writer, IBookingConfirmationLookup lookup,
        Guid tenantA, Guid tenantB, Guid site, Guid court, Guid coach, DateTimeOffset occupiedFrom)
    {
        choice = new(site,new(Service,Initial),court,coach,occupiedFrom.AddMinutes(5),45);
        var a = Rule(tenantA, Initial, "2044-01-01T00:00:00Z", "[45,90]", "null");
        var b = Rule(tenantB, Initial, "2044-01-01T00:00:00Z", "null", """{"min":30,"max":90,"step":15}""");
        // A later publication covering the same future game. The two editions deliberately agree on 45.
        var next = Rule(tenantA, Changed, "2044-01-15T11:00:00+03:00", "[45,60]", "null", 2);
        var rebased = Rule(tenantA, Initial, "2044-01-01T00:00:00Z", "[45,90]", "null", 2);
        calendar = BookingServiceTimes.Parse($"[{a},{b}]") ?? throw new ProofFailure("Invalid service fixtures.");
        replacement = $"[{b},{next},{rebased}]";
        // Separate application state and the same PostgreSQL. Reuse pools to keep the backend wait observable.
        var previous = BookingServiceTimes.Parse($"[{a},{b}]") ?? throw new ProofFailure("Invalid previous service.");
        lagging = new(previous, resolver, writer);
        afternoon = choice with { Start = choice.Start.AddHours(6) };
        laggingOffers = new(previous, new PostgresBookingAvailability(resolver, writer), afternoon);
        currentOffers = new(calendar, new PostgresBookingAvailability(resolver, writer), CurrentAfternoon);
        Offers = new(calendar, new PostgresBookingAvailability(resolver, writer), choice);
        booking = new(calendar,resolver,writer);
        recovery = new(calendar,lookup);

        string Rule(Guid tenant,Guid edition,string from,string minutes,string range,long revision=1) => $$$"""
            {"tenant":"{{{tenant}}}", "venue":"{{{site}}}", "service":"{{{Service}}}", "version":"{{{edition}}}",
             "scheduleRevision":{{{revision}}}, "from":"{{{from}}}", "minutes":{{{minutes}}}, "range":{{{range}}},
             "court":{"beforeSeconds":300,"afterSeconds":600}, "coach":{"beforeSeconds":120,"afterSeconds":180}}
            """;
    }

    internal ConfirmBookingCommand Intent(VerifiedVenueCalendarContext context)
    {
        var window = calendar.Current(context,choice) ?? throw new ProofFailure("Service missing.");
        if (window.Start.UtcDateTime != new DateTime(2044,1,15,8,5,0,DateTimeKind.Utc) ||
            window.End != choice.Start.AddMinutes(45) || window.Court is not { Before:300, After:600 } ||
            window.Coach is not { Before:120, After:180 })
            throw new ProofFailure("Wrong server service times.");
        return ServiceBooking.Command(window,choice.Service,Key);
    }

    internal async Task CheckBeforeAsync(VerifiedVenueCalendarContext a,VerifiedVenueCalendarContext b,
        CancellationToken ct)
    {
        var hour = choice with { Minutes=60 };
        if (await booking.ReadAsync(a,choice,ct) != AvailabilityDecision.Eligible ||
            await booking.ReadAsync(a,hour,ct) != AvailabilityDecision.Unavailable ||
            await booking.ReadAsync(b,hour,ct) != AvailabilityDecision.Eligible ||
            await booking.ReadAsync(a,choice with { Coach=null },ct) != AvailabilityDecision.Unavailable ||
            await booking.ReadAsync(a,choice with { Start=choice.Start.AddMinutes(-65) },ct) != AvailabilityDecision.OutsideHours ||
            await booking.ConfirmAsync(a,hour,Key,ct) is not { Status:ConfirmBookingStatus.Unavailable, Receipt:null })
            throw new ProofFailure("Service rules, scope or padded opening edge did not hold.");
    }

    internal ValueTask<ObservedConfirm> ConfirmAsync(VerifiedVenueCalendarContext context,CancellationToken ct) =>
        booking.ConfirmObservedAsync(context,choice,Key,ct);

    internal ServiceReload Reload() => calendar.TryReload(replacement);

    internal ValueTask<AvailabilityDecision> AfternoonAsync(VerifiedVenueCalendarContext context,
        bool changed, CancellationToken ct) =>
        booking.ReadAsync(context, changed ? CurrentAfternoon : afternoon, ct);

    private BookingSelectionRequest CurrentAfternoon => afternoon with { Service = new(Service, Changed) };

    internal ConfirmBookingCommand CurrentIntent(VerifiedVenueCalendarContext context)
    {
        var request = choice with { Service = new(Service, Changed) };
        var window = calendar.Current(context, request) ?? throw new ProofFailure("Current service missing.");
        return ServiceBooking.Command(window, request.Service, Key);
    }

    internal async Task CheckAheadAsync(VerifiedVenueCalendarContext a, CancellationToken ct)
    {
        if (await lagging.ReadAsync(a, afternoon, ct) != AvailabilityDecision.Eligible ||
            await laggingOffers.PreviewAsync(a, ct) != 1100 ||
            await AfternoonAsync(a, true, ct) != AvailabilityDecision.Unavailable ||
            await currentOffers.PreviewAsync(a, ct) is not null ||
            await booking.ConfirmObservedAsync(a, CurrentAfternoon, "fixture-d5-early-publication", ct) is not
                { Phase: ConfirmBookingPhase.AvailabilityRejected, Availability: AvailabilityDecision.Unavailable,
                  Result.Receipt: null })
            throw new ProofFailure("New service used before its schedule publication.");
    }

    internal ValueTask<ObservedConfirm> StaleWriteAsync(VerifiedVenueCalendarContext a, CancellationToken ct) =>
        lagging.ConfirmObservedAsync(a, afternoon, "fixture-d5-stale-publication", ct);

    internal async Task CheckLaggingAsync(VerifiedVenueCalendarContext a, CancellationToken ct)
    {
        if (await lagging.ReadAsync(a, afternoon, ct) != AvailabilityDecision.Unavailable ||
            await lagging.ReadAsync(a, choice, ct) != AvailabilityDecision.Unavailable ||
            await laggingOffers.PreviewAsync(a, ct) is not null ||
            await currentOffers.PreviewAsync(a, ct) != 1100 ||
            await booking.ReadAsync(a, choice with { Service = new(Service, Changed) }, ct) != AvailabilityDecision.Occupied)
            throw new ProofFailure("Stale instance returned availability or price, or current instance lost its slot.");
    }

    internal async Task CheckReceiptsAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, ConfirmBookingReceipt oldA, ConfirmBookingReceipt oldB,
        CancellationToken ct)
    {
        // Caller blocks even SELECT on current policies and writes to all receipt and ledger tables.
        var current = choice with { Service=new(Service,Changed) };
        if (calendar.Current(a,choice) is not null || calendar.Current(a,current) is null ||
            await booking.ConfirmAsync(a,choice,Key,ct) is not { Status:ConfirmBookingStatus.Unavailable, Receipt:null } ||
            await booking.ConfirmObservedAsync(a,current,Key,ct) is not { Phase:ConfirmBookingPhase.ReceiptMismatch } ||
            (await recovery.LookupAsync(a,choice,Key,ct)).Receipt != oldA ||
            (await recovery.LookupAsync(b,choice,Key,ct)).Receipt != oldB ||
            await recovery.LookupAsync(a,current,Key,ct) is not { Status:ConfirmationLookupStatus.Indeterminate, Receipt:null } ||
            await recovery.LookupAsync(revoked,choice,Key,ct) is not { Status:ConfirmationLookupStatus.Unavailable, Receipt:null })
            throw new ProofFailure("Wrong service receipt after a rule change.");
        Console.WriteLine("D5 service times: A list, B stepped range, 45 min plus separate court and coach buffers, " +
            "new edition denied old key, original receipts recovered with writes blocked.");
    }
}
