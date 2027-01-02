using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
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
    private PreparedServicePrice? prepared;
    private PreparedServicePrice? alternative;
    private PreparedServicePrice Original => prepared ?? throw new ProofFailure("No prepared selection.");

    internal ServicePriceOfferProof Offers { get; }

    internal Task CheckLessonWebAsync(PostgresServiceBookingHistory history, VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, CancellationToken ct) => Offers.CheckLessonWebAsync(booking, history, a, b, ct);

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
        laggingOffers = new(previous, new PostgresBookingAvailability(resolver, writer), afternoon,
            ServicePriceOfferProof.Afternoon);
        currentOffers = new(calendar, new PostgresBookingAvailability(resolver, writer), CurrentAfternoon,
            ServicePriceOfferProof.Afternoon);
        Offers = new(calendar, new PostgresBookingAvailability(resolver, writer), choice, ServicePriceOfferProof.Morning);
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
        // Same instant and resource IDs, two venue clocks. Neither the client's offset nor the
        // padded reservation may determine the local display.
        var shifted = choice with { Start = choice.Start.ToOffset(TimeSpan.FromMinutes(345)) };
        var berlin = await booking.ReadSlotAsync(a, shifted, ct);
        var utc = await booking.ReadSlotAsync(b, shifted, ct);
        if (berlin is not { Zone: "Europe/Berlin" } || utc is not { Zone: "UTC" } ||
            !berlin.Start.EqualsExact(choice.Start.ToOffset(TimeSpan.FromHours(1))) ||
            !berlin.End.EqualsExact(choice.Start.AddMinutes(45).ToOffset(TimeSpan.FromHours(1))) ||
            !utc.Start.EqualsExact(choice.Start.ToUniversalTime()) ||
            !utc.End.EqualsExact(choice.Start.AddMinutes(45).ToUniversalTime()) ||
            !berlin.Matches(new DateTime(2044, 1, 15, 9, 5, 0), TimeSpan.FromHours(1)) ||
            berlin.Matches(shifted.Start.DateTime, shifted.Start.Offset) ||
            await booking.ReadSlotAsync(a with { RegisteredPublicId = b.RegisteredPublicId }, shifted, ct) is not null ||
            await booking.ReadSlotAsync(a, shifted with { Minutes = 60 }, ct) is not null ||
            await booking.ReadSlotAsync(a, shifted with { Start = choice.Start.AddHours(-2) }, ct) is not null)
            throw new ProofFailure("Local service slot disclosed without authority or used the wrong clock.");

        var hour = choice with { Minutes=60 };
        if (await booking.ReadAsync(a,choice,ct) != AvailabilityDecision.Eligible ||
            await booking.ReadAsync(a,hour,ct) != AvailabilityDecision.Unavailable ||
            await booking.ReadAsync(b,hour,ct) != AvailabilityDecision.Eligible ||
            await booking.ReadAsync(a,choice with { Coach=null },ct) != AvailabilityDecision.Unavailable ||
            await booking.ReadAsync(a,choice with { Start=choice.Start.AddMinutes(-65) },ct) != AvailabilityDecision.OutsideHours ||
            await booking.ConfirmAsync(a,hour,Key,ct) is not { Status:ConfirmBookingStatus.Unavailable, Receipt:null })
            throw new ProofFailure("Service rules, scope or padded opening edge did not hold.");
    }

    internal async Task CheckStartsAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        bool occupied, CancellationToken ct)
    {
        await Offers.CheckPricesAsync(booking, a, b, occupied, ct);
        if (!occupied)
            prepared = await Offers.PrepareHistoryAsync(a, Key, ct);
        var shifted = choice with { Start = choice.Start.ToOffset(TimeSpan.FromMinutes(345)) };
        var berlin = await booking.ReadStartsAsync(a, shifted, 5, 30, ct);
        var utc = await booking.ReadStartsAsync(b, shifted, 5, 30, ct);
        // 09:35 finishes cleanup exactly at 10:30. 10:05 and 10:35 hit the break.
        int[] expected = occupied ? [120] : [0, 30, 120];
        if (berlin is null || utc is null ||
            !berlin.Select(s => s.Start).SequenceEqual(expected.Select(m => choice.Start.AddMinutes(m))) ||
            !utc.Select(s => s.Start).SequenceEqual(Enumerable.Range(0, 5).Select(i => choice.Start.AddMinutes(i * 30))) ||
            berlin.Any(s => s.Zone != "Europe/Berlin" || s.Start.Offset != TimeSpan.FromHours(1)) ||
            utc.Any(s => s.Zone != "UTC" || s.Start.Offset != TimeSpan.Zero) ||
            berlin.Concat(utc).Any(s => s.End - s.Start != TimeSpan.FromMinutes(45)) ||
            await booking.ReadStartsAsync(a with { RegisteredPublicId = b.RegisteredPublicId }, shifted, 5, 30, ct) is not null ||
            await booking.ReadStartsAsync(a, shifted with { Start = choice.Start.AddHours(1) }, 2, 30, ct) is not [])
            throw new ProofFailure("Service start search lost an edge, scope or occupancy.");
        if (occupied)
            Console.WriteLine("D5 service starts: 3 then 1 in A, 5 then 5 in B, padded break and foreign route checked.");
    }

    internal ConfirmBookingCommand SelectedIntent(VerifiedVenueCalendarContext context) =>
        Intent(context) with { PriceChecksum = Original.Checksum };

    internal async Task<ConfirmBookingCommand> ExpirePendingAsync(VerifiedVenueCalendarContext context, CancellationToken ct)
    {
        alternative = await Offers.ExpirePendingAsync(booking, context, Key, ct);
        if (await RecoverAsync(context, ct) is not
            { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null })
            throw new ProofFailure("An expired attempt left a recoverable price or receipt.");
        if (alternative.Checksum == Original.Checksum ||
            alternative.Source.Offer.Price.Id == Original.Source.Offer.Price.Id ||
            alternative.Source.Offer.Price.MinorUnits != Original.Source.Offer.Price.MinorUnits)
            throw new ProofFailure("Expected two independent selections with equal totals.");
        return Intent(context) with { PriceChecksum = alternative.Checksum };
    }

    internal ValueTask<ObservedConfirm> ConfirmSelectionAsync(VerifiedVenueCalendarContext context, CancellationToken ct) =>
        booking.ConfirmSelectionAsync(context, choice with { Start = Original.Source.Slot.Start }, Key,
            Offers.ActiveBook, Original, ct);

    internal ValueTask<ObservedConfirm> ConfirmAsync(VerifiedVenueCalendarContext context,CancellationToken ct) =>
        booking.ConfirmObservedAsync(context,choice,Key,ct);

    // Keep the morning v2 confirmation with A's key. Only the new afternoon
    // confirmation in B has its own displayed quote and stored document.
    internal async Task<PricedReceipt> ConfirmWestAsync(VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, IServiceSelectionLookup lookup, ServiceDraftHistoryProof history,
        PostgresServiceBookingHistory access, CancellationToken ct)
    {
        const string key = "fixture-d5-west";
        var afternoonRates = currentOffers.CreateSource(a, b, archiveCapacity: 2);
        var lessons = laggingOffers.WestLesson(booking, afternoonRates, b);
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var digest = StaffCodeVerifier.Digest(code);
        var staff = new HistoryStaffSessions.Assignment(b, afternoon.Venue, "Администратор запада");
        var sessions = new HistoryStaffSessions(TimeProvider.System, id => id == digest ? staff : null,
            access.CheckStaffAsync);
        var request = afternoon with { Start = afternoon.Start.ToUniversalTime() };
        int dispatches = 0;
        (SubmittedServiceChoice Choice, ConfirmBookingReceipt Receipt)? committed = null;
        async Task DispatchAsync(ServiceLessonConfirmation pending, HistoryStaffSessions.Ticket ticket,
            ServiceLessonRead.Option view, CancellationToken token)
        {
            if (Interlocked.Increment(ref dispatches) != 1 || view.Quote == Offers.DisplayedClaim.QuoteId ||
                view is not { Minutes: 45, MinorUnits: "1800", Start: "2044-01-15T14:05:00.000000+00:00",
                    End: "2044-01-15T14:50:00.000000+00:00" })
                throw new ProofFailure("Unexpected afternoon selection for West.");
            var document = pending.LookupDocument;
            var expected = new SubmittedServiceChoice(request, key,
                new(view.Quote, new(request.Start, request.Start.AddMinutes(45)), "XXX", 1800));
            if (document != ServiceChoiceDocument.Encode(expected) ||
                await ServiceChoiceDocument.CheckAsync(lookup, b, document, token) is not null ||
                await pending.SubmitAsync(a, booking, token, ticket.View) is not null ||
                await pending.SubmitAsync(b, booking, token, Guid.NewGuid()) is not null ||
                await pending.SubmitAsync(b, booking, token) is not null)
                throw new ProofFailure("West lookup existed before dispatch or another login could submit.");
            await sessions.RequireOpenAsync(ticket, token);
            var attempts = await Task.WhenAll(pending.SubmitAsync(b, booking, token, ticket.View).AsTask(),
                pending.SubmitAsync(b, booking, token, ticket.View).AsTask());
            var displayed = JsonSerializer.SerializeToElement(new object[] {
                view.Quote, view.Start, view.End, view.Minutes, view.MinorUnits
            });
            if (attempts is not [{ Phase: ConfirmBookingPhase.Committed, Result.Status: ConfirmBookingStatus.Confirmed,
                    Result.Receipt: { } saved }, null] || await pending.SubmitAsync(b, booking, token, ticket.View) is not null ||
                await ServiceLessonConfirmation.PrepareAsync(lessons, b, afternoon.Venue, displayed, key, token, ticket.View) is not null)
                throw new ProofFailure("Expected one West confirmation and no further dispatch.");
            await CheckWestLookupAsync(lookup, b, a, document, saved.Booking, token);
            committed = (expected, saved);
        }

        var order = new ServiceLessonOrder(lessons, sessions, b, afternoon.Venue, _ => key, lookup, DispatchAsync);
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var app = StandReceiptHost.CreateReceiptProofHost();
        HistoryStaffHost.Map(app, secret, sessions, null, ct, lessons, order);
        await app.StartAsync(ct);
        try
        {
            var api = StandReceiptHost.ReceiptProofAddress(app).Port;
            await ServiceHistoryWebProof.RunWebAsync(JsonSerializer.Serialize(new { api, key = secret, code }), ct, order: true);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
        if (dispatches != 1 || committed is not { } result)
            throw new ProofFailure("The staff order did not commit exactly once.");
        var (submitted, receipt) = result;
        var claim = submitted.Displayed;
        var recovered = await recovery.LookupPricedAsync(b, request, key, claim, ct);
        if (recovered is not { Status: ConfirmationLookupStatus.Confirmed, Price: { MinorUnits: 1800,
                BaseMinorUnits: 1950, DiscountMinorUnits: 150,
                Zone: "UTC", Slices: [{ MinorUnitsPerHour: 2600 }] } } || recovered.Receipt != receipt ||
            recovered.Price.QuoteId != claim.QuoteId || recovered.Price.ExpiresAt != request.Start.AddMinutes(-115) ||
            await recovery.LookupPricedAsync(a, request, key, claim, ct) is not { Receipt: null, Price: null })
            throw new ProofFailure("West price did not survive its original lookup or crossed clubs.");
        await Offers.CheckWestDraftAsync(b, lookup, submitted, afternoonRates, history, receipt.Booking, ct);
        Console.WriteLine("D5 lesson confirmation: Next.js West 30/45, verified 1950 - 150, one dispatch, discarded reply, exact receipt recovered by read, second device denied, fresh login read with original proof only.");
        return new(receipt, claim, recovered.Price);
    }

    internal static async Task CheckWestLookupAsync(IServiceSelectionLookup lookup, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext a, string document, Guid booking, CancellationToken ct)
    {
        var reply = await ServiceChoiceDocument.CheckAsync(lookup, b, document, ct);
        var changed = document.Replace("\"minorUnits\":\"1800\"", "\"minorUnits\":\"1950\"", StringComparison.Ordinal);
        if (reply != "{\"booking\":\"" + booking + "\",\"choice\":" + document + "}" || changed == document ||
            await ServiceChoiceDocument.CheckAsync(lookup, b, changed, ct) is not null ||
            await ServiceChoiceDocument.CheckAsync(lookup, a, document, ct) is not null)
            throw new ProofFailure("West lookup lost the selection, accepted the gross price or crossed clubs.");
    }

    internal ServiceReload Reload() => calendar.TryReload(replacement);

    internal async Task<(ServicePriceOfferProof.Selection A, ServicePriceOfferProof.Selection B)>
        SelectAfternoonsAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b, CancellationToken ct)
    {
        // Both views belong to the same live operator book. Use the original service
        // details for the initial search, before publishing A's new schedule.
        var shared = currentOffers.CreateBook(booking, a, b);
        var left = await laggingOffers.SelectAsync(shared, a, true, ct);
        var right = await laggingOffers.SelectAsync(shared, b, false, ct);
        if (await left.CheckAsync(ct) is null || await right.CheckAsync(ct) is null)
            throw new ProofFailure("Afternoon selection missing before publication.");
        return (left, right);
    }

    internal async Task<ServicePriceOfferProof.Selection> CheckPublishedAfternoonsAsync(ServicePriceOfferProof.Selection a,
        ServicePriceOfferProof.Selection b, CancellationToken ct)
    {
        var fresh = await currentOffers.SelectAsync(a.Book, a.Context, true, ct);
        if (await a.CheckAsync(ct) is not null || fresh.View.QuoteId == a.View.QuoteId ||
            (fresh.View with { QuoteId = a.View.QuoteId }) != a.View ||
            !fresh.View.Start.EqualsExact(a.View.Start) || !fresh.View.End.EqualsExact(a.View.End) ||
            (await fresh.CheckAsync(ct))?.Price.Id != fresh.View.QuoteId ||
            (await b.CheckAsync(ct))?.Price.Id != b.View.QuoteId)
            throw new ProofFailure("A stale price survived publication or B lost its unchanged selection.");
        Console.WriteLine("D5 selection: same time and price, new ID required for A, original B still valid.");
        return fresh;
    }

    internal Task<ServicePriceOfferProof.Selection> SelectForConfirmationAsync(VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, CancellationToken ct) =>
        currentOffers.SelectAsync(currentOffers.CreateBook(booking, a, b), a, true, ct);

    internal async Task CheckLiveTariffAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        TariffPublication update, CancellationToken ct)
    {
        const string firstKey = "fixture-d5-live-rate";
        const string secondKey = "fixture-d5-live-other";
        var rates = currentOffers.CreateSource(a, b);
        var left = currentOffers.Open(booking, rates);
        var right = currentOffers.Open(booking, rates);
        var first = await currentOffers.SelectAsync(left, a, true, ct);
        var second = await currentOffers.SelectAsync(right, a, true, ct);
        var other = await laggingOffers.SelectAsync(right, b, false, ct);
        var firstPrice = await first.PrepareAsync(firstKey, ct);
        var secondPrice = await second.PrepareAsync(secondKey, ct);
        var observed = false;
        var result = await booking.ConfirmSelectionAsync(a, first.Request, firstKey, left, firstPrice, ct,
            (attempt, token) =>
            {
                token.ThrowIfCancellationRequested();
                // The price and all effects already exist in the open transaction.
                // Only the shared source changes. Neither book receives a notification.
                if (observed || attempt.Xid.Length == 0 || !rates.TryPublish(update.Scope, 1, update.Active))
                    throw new ProofFailure("Expected one rate change before commit.");
                observed = true;
                return ValueTask.CompletedTask;
            });
        if (!observed || ReferenceEquals(left, right) || first.View.QuoteId == second.View.QuoteId ||
            result is not { Phase: ConfirmBookingPhase.PriceChanged, Result.Receipt: null } ||
            rates.Read(update.Scope) is not { Revision: 2, Active: { } revised } ||
            !revised.SameDefinition(update.Active) ||
            await ConfirmAfternoonAsync(second, secondKey, secondPrice, ct) is not
                { Phase: ConfirmBookingPhase.PriceChanged, Result.Receipt: null })
            throw new ProofFailure("A shared rate change must invalidate both prepared selections.");
        await first.CheckNewPriceAsync(first.Terms with { Version = revised }, other, ct);
        await second.CheckNewPriceAsync(second.Terms with { Version = revised }, other, ct);
    }

    internal async Task CheckReplicaAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        TariffPublication update, bool sendNotice, CancellationToken ct)
    {
        var key = sendNotice ? "fixture-d5-replica" : "fixture-d5-late-notice";
        const string otherKey = "fixture-d5-lagging-reader";
        var issuer = currentOffers.CreateSource(a, b, archiveCapacity: 2);
        var scope = update.Scope;
        var foreign = scope with { TenantId = b.Session.Scope.TenantId };
        var replica = TariffSource.Replica.Create([scope, foreign], issuer)!;
        var original = issuer.Capture(scope)!;
        var neighbor = issuer.Capture(foreign)!;
        if (!replica.Announce(scope, original.Manifest) || !replica.Install(scope, original.Contents) ||
            !replica.Announce(foreign, neighbor.Manifest) || !replica.Install(foreign, neighbor.Contents))
            throw new ProofFailure("Could not load both tariff plans.");
        var book = currentOffers.Open(booking, replica.Reader);
        var peer = sendNotice ? replica : TariffSource.Replica.Create([scope, foreign], issuer)!;
        if (!peer.Refresh(scope) || !peer.Refresh(foreign))
            throw new ProofFailure("The second reader could not get the initial rates.");
        var another = currentOffers.Open(booking, peer.Reader);
        var first = await currentOffers.SelectAsync(book, a, true, ct);
        var second = await currentOffers.SelectAsync(another, a, true, ct);
        var other = await laggingOffers.SelectAsync(another, b, false, ct);
        var prepared = await first.PrepareAsync(key, ct);
        var preparedPeer = await second.PrepareAsync(otherKey, ct);
        TariffArchive? changed = null;
        var observed = await booking.ConfirmSelectionAsync(a, first.Request, key, book, prepared, ct,
            (pending, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (pending.Xid.Length == 0 || changed is not null || !issuer.TryPublish(scope, 1, update.Active))
                    throw new ProofFailure("Expected a single new publication after tentative inserts.");
                changed = issuer.Capture(scope)!;
                if (sendNotice && !replica.Announce(scope, changed.Manifest))
                    throw new ProofFailure("The trusted announcement was declined.");
                return ValueTask.CompletedTask;
            });
        if (changed is null || update.Active is not { } revised ||
            observed is not { Phase: ConfirmBookingPhase.PriceChanged, Result.Receipt: null } ||
            await ConfirmAfternoonAsync(second, otherKey, preparedPeer, ct) is not
                { Phase: ConfirmBookingPhase.PriceChanged, Result.Receipt: null } ||
            replica.Install(scope, original.Contents) || replica.Install(scope, neighbor.Contents) ||
            await second.CheckAsync(ct) is not null || await first.CheckAsync(ct) is not null ||
            await book.SearchAsync(a, first.Request, 1, 1, first.Terms, first.View.ExpiresAt, ct) is not null ||
            await another.SearchAsync(a, second.Request, 1, 1, second.Terms with { Version = revised },
                second.View.ExpiresAt, ct) is not null ||
            (await other.CheckAsync(ct))?.Price.MinorUnits != 1800)
            throw new ProofFailure("An undelivered tariff allowed a booking or changed the neighboring club.");
        if (sendNotice ? !replica.Install(scope, changed.Contents) :
            ReferenceEquals(replica, peer) || !replica.Refresh(scope) || peer.Reader.Read(scope) is not null ||
            !peer.Refresh(scope))
            throw new ProofFailure("Readers could not advance independently after the rate change.");
        if (replica.Announce(scope, original.Manifest) || peer.Announce(scope, original.Manifest))
            throw new ProofFailure("A delayed announcement rolled back the active publication.");
        await first.CheckNewPriceAsync(first.Terms with { Version = revised }, other, ct);
        await second.CheckNewPriceAsync(second.Terms with { Version = revised }, other, ct);
    }

    internal async Task CheckTariffHistoryAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        TariffPublication update, CancellationToken ct)
    {
        var running = currentOffers.CreateBook(booking, a, b);
        var initial = await currentOffers.SelectAsync(running, a, true, ct);
        var other = await laggingOffers.SelectAsync(running, b, false, ct);
        var scope = initial.Terms.Scope.Tariff;
        var first = TariffPublication.Create(scope, 1, initial.Terms.Version)!;
        var neighbor = TariffPublication.Create(other.Terms.Scope.Tariff, 1, other.Terms.Version)!;
        var pause = TariffPublication.Create(scope, 3, null)!;
        var resume = TariffPublication.Create(scope, 4,
            TariffVersion.Create(scope, Guid.NewGuid(), "XXX", update.Active!.Rates))!;
        // A missing second edition must neither suspend A nor consume the ID of the new price.
        if (running.TrySynchronize(pause) || running.TryCatchUp(resume, [pause]) ||
            (await initial.CheckAsync(ct))?.Price.Id != initial.View.QuoteId ||
            !running.TryCatchUp(resume, [update, pause]) ||
            running.TrySynchronize(TariffPublication.Create(scope, 5, update.Active)!))
            throw new ProofFailure("Incomplete history replaced the active tariff or lost an intermediate ID.");
        await initial.CheckNewPriceAsync(initial.Terms with { Version = resume.Active! }, other, ct);

        // The restarted reader receives independent canonical copies. No offers migrate with the rates.
        var restored = TariffSource.FromHistory([Copy(pause), Copy(neighbor)], [Copy(first), Copy(update)])
            ?? throw new ProofFailure("Could not reload a complete tariff history.");
        var cold = currentOffers.Open(booking, restored);
        var unaffected = await laggingOffers.SelectAsync(cold, b, false, ct);
        var loaded = Copy(resume);
        if (await cold.SearchAsync(a, initial.Request, 1, 1, initial.Terms, initial.View.ExpiresAt, ct) is not null ||
            restored.TrySynchronize(TariffPublication.Create(scope, 4, first.Active)!) ||
            restored.TrySynchronize(TariffPublication.Create(scope, 4, update.Active)!) ||
            !restored.TrySynchronize(loaded) || !resume.Active!.SameDefinition(loaded.Active))
            throw new ProofFailure("A paused plan resumed with a previously used version.");
        await (initial with { Book = cold }).CheckNewPriceAsync(initial.Terms with { Version = loaded.Active! },
            unaffected, ct);

        static TariffPublication Copy(TariffPublication value) =>
            TariffPublication.Decode(value.Scope, value.Revision, value.Active?.Id, value.Encode())
                ?? throw new ProofFailure("Invalid tariff document in the history.");
    }

    internal ValueTask<ObservedConfirm> ConfirmAfternoonAsync(ServicePriceOfferProof.Selection selected,
        string key, PreparedServicePrice price, CancellationToken ct) =>
        booking.ConfirmSelectionAsync(selected.Context, selected.Request, key, selected.Book, price, ct,
            (_, _) => throw new ProofFailure("A superseded selection reached the pending ledger."));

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
            await booking.ReadSlotAsync(a, CurrentAfternoon, ct) is not null ||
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
            await lagging.ReadSlotAsync(a, afternoon, ct) is not null ||
            await lagging.ReadStartsAsync(a, afternoon, 3, 15, ct) is not null ||
            await booking.ReadSlotAsync(a, CurrentAfternoon, ct) is not { Zone: "Europe/Berlin" } ||
            await booking.ReadSlotAsync(a, choice with { Service = new(Service, Changed) }, ct) is not null ||
            await currentOffers.PreviewAsync(a, ct) != 1100 ||
            await booking.ReadAsync(a, choice with { Service = new(Service, Changed) }, ct) != AvailabilityDecision.Occupied)
            throw new ProofFailure("Stale instance returned availability or price, or current instance lost its slot.");
    }

    internal async Task CheckRevokedSlotAsync(VerifiedVenueCalendarContext revoked, CancellationToken ct)
    {
        if (await booking.ReadSlotAsync(revoked, CurrentAfternoon, ct) is not null ||
            await booking.ReadStartsAsync(revoked, CurrentAfternoon, 3, 15, ct) is not null ||
            await booking.ReadStartsAsync(revoked, new(CurrentAfternoon, 3, 15, [60]), ct) is not null)
            throw new ProofFailure("A revoked session saw a venue slot.");
        Console.WriteLine("D5 service slots: Berlin 09:05-09:50 +01:00, UTC 08:05-08:50, " +
            "input offset ignored, occupied, stale and revoked denied.");
    }

    internal ValueTask<PricedConfirmationResult> RecoverAsync(VerifiedVenueCalendarContext context, CancellationToken ct) =>
        recovery.LookupPricedAsync(context, choice, Key, Offers.DisplayedClaim, ct);

    internal SubmittedServiceChoice Submitted => new(choice with { Start = Offers.DisplayedClaim.Window.Start },
        Key, Offers.DisplayedClaim);

    // Both the original and the restored process use a reader with no calendar or confirmation method.
    internal static async Task<PricedConfirmationResult> CheckSelectionRecoveryAsync(IServiceSelectionLookup reader,
        SubmittedServiceChoice submitted, Guid anotherOffer, VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, VerifiedVenueCalendarContext revoked, CancellationToken ct)
    {
        var claim = submitted.Displayed;
        var selected = submitted.Selection;
        var first = await reader.LookupSelectionAsync(a, submitted, ct);
        if (first is not { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } receipt,
                Price: { MinorUnits: 1100, Slices: [{ MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 1800 }] } price } ||
            price.QuoteId != claim.QuoteId || !claim.MatchesDisplay(price.Start, price.End))
            throw new ProofFailure("The original selection could not be recovered without a service catalog.");

        SubmittedServiceChoice[] wrong =
        [
            submitted with { Key = "fixture-d5-no-such-selection" },
            submitted with { Displayed = claim with { QuoteId = anotherOffer } },
            submitted with { Displayed = claim with { Window = new(claim.Window.Start, claim.Window.End.ToUniversalTime()) } },
            submitted with { Selection = selected with { Court = Guid.NewGuid() } },
            submitted with { Selection = selected with { Coach = null } },
            submitted with { Selection = selected with { Coach = Guid.NewGuid() } },
            submitted with { Selection = selected with { Service = new(Service, Changed) } }
        ];
        foreach (var other in wrong)
            if (!other.Valid || await reader.LookupSelectionAsync(a, other, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Price: null, Receipt: null })
                throw new ProofFailure("A different selection disclosed a result or allowed a retry.");
        if (await reader.LookupSelectionAsync(b, submitted, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Price: null, Receipt: null } ||
            await reader.LookupSelectionAsync(revoked, submitted, ct) is not
                { Status: ConfirmationLookupStatus.Unavailable, Price: null, Receipt: null } ||
            await reader.LookupSelectionAsync(a, submitted, ct) is not
                { Status: ConfirmationLookupStatus.Confirmed, Price: { } repeat, Receipt: { } same } ||
            same != receipt || !price.Slices.SequenceEqual(repeat.Slices) || price with { Slices = repeat.Slices } != repeat)
            throw new ProofFailure("Selection recovery crossed clubs, ignored revocation or lost the original result.");
        return first;
    }

    internal Guid AlternativeQuote => alternative?.Source.Offer.Price.Id ??
        throw new ProofFailure("Missing second offer for the same amount.");

    // Same no-write locks as the receipt lookup. No plan rows are needed from PostgreSQL.
    internal async Task CheckTariffComparisonAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, TariffArchiveProof.Transfer data, IServiceSelectionLookup lookup,
        PricedReceipt berlin, PricedReceipt west, CancellationToken ct)
    {
        ValueTask<ServiceTariffComparison?> Read(VerifiedVenueCalendarContext context, TariffArchive archive) =>
            ServiceTariffComparison.ReadAsync(recovery, context, choice, Key, Offers.DisplayedClaim,
                archive.Manifest, archive.Contents, ct);
        if (await Read(a, data.Stopped) is not
            {
                BookedRevision: 1, Currency: "XXX", BaseMinorUnits: 1100, DiscountMinorUnits: null,
                BookedMinorUnits: 1100, Later: [
                    { Revision: 2, State: LaterRateState.Priced, Currency: "XXX", BaseMinorUnits: 1300 },
                    { Revision: 3, State: LaterRateState.Priced, Currency: "XXX", BaseMinorUnits: 1400 },
                    { Revision: 4, State: LaterRateState.Paused, Currency: null, BaseMinorUnits: null }]
            } ||
            await Read(b, data.Stopped) is not null || await Read(b, data.Neighbor) is not null ||
            await Read(a, data.Neighbor) is not null || await Read(revoked, data.Stopped) is not null)
            throw new ProofFailure("A comparison lost the original price or crossed a session or club boundary.");
        var resumed = Offers.ResumeWithSameTotal(a, b);
        if (await Read(a, resumed) is not { BookedRevision: 1, BookedMinorUnits: 1100,
                Later: [_, _, { State: LaterRateState.Paused },
                    { Revision: 5, State: LaterRateState.Priced, BaseMinorUnits: 1100 }] })
            throw new ProofFailure("The equal-total edition displaced the booked revision.");
        await CheckAlternatingAsync(lookup, a, b, Submitted, berlin,
            new(afternoon with { Start = west.Displayed.Window.Start }, "fixture-d5-west", west.Displayed), west, ct);
        Console.WriteLine("D5 tariff comparison: receipt A 1100 matched revision 1, later bases 1300 and 1400 then paused, writes blocked, B and revoked denied. A resumed at 1100 with new rates, B/A/B exact, swapped quotes denied.");
    }

    internal sealed record PricedReceipt(ConfirmBookingReceipt Receipt, QuoteClaim Displayed, HistoricalServicePrice Price);

    internal static async Task CheckAlternatingAsync(IServiceSelectionLookup reader,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b, SubmittedServiceChoice first, PricedReceipt berlin,
        SubmittedServiceChoice second, PricedReceipt west, CancellationToken ct)
    {
        static bool Exact(PricedConfirmationResult result, PricedReceipt expected) =>
            result is { Status: ConfirmationLookupStatus.Confirmed, Price: { } price } &&
            result.Receipt == expected.Receipt && expected.Displayed.MatchesDisplay(price.Start, price.End) &&
            price.Slices.SequenceEqual(expected.Price.Slices) && price with { Slices = expected.Price.Slices } == expected.Price;

        var wrongA = first with { Displayed = first.Displayed with { QuoteId = west.Displayed.QuoteId } };
        var wrongB = second with { Displayed = second.Displayed with { QuoteId = berlin.Displayed.QuoteId } };
        var gross = second with { Displayed = second.Displayed with { MinorUnits = 1950 } };
        if (berlin.Price.TariffVersionId != west.Price.TariffVersionId || berlin.Price.PlanId == west.Price.PlanId ||
            !Exact(await reader.LookupSelectionAsync(b, second, ct), west) ||
            !Exact(await reader.LookupSelectionAsync(a, first, ct), berlin) ||
            !Exact(await reader.LookupSelectionAsync(b, second, ct), west) ||
            await reader.LookupSelectionAsync(a, wrongA, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await reader.LookupSelectionAsync(b, gross, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await reader.LookupSelectionAsync(b, wrongB, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null })
            throw new ProofFailure("D5 alternating reads changed a receipt or mixed the two offers.");
    }

    // Both processes build the same ordered evidence independently. Only the
    // controller compares it. DateTimeOffset serialization retains each offset.
    internal static string ReceiptEvidence(PricedReceipt berlin, PricedReceipt west, ConfirmBookingReceipt legacy)
    {
        var value = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { Format = "D5/receipts/v2", Berlin = berlin, West = west, LegacyWest = legacy });
        return "D5 receipt evidence: v2/" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(value));
    }

    internal async Task CheckReceiptsAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        VerifiedVenueCalendarContext revoked, ConfirmBookingReceipt oldA, ConfirmBookingReceipt oldB,
        PricedReceipt west, CancellationToken ct)
    {
        // Caller blocks even SELECT on current policies and writes to all receipt and ledger tables.
        var current = choice with { Service=new(Service,Changed) };
        if (calendar.Current(a,choice) is not null || calendar.Current(a,current) is null ||
            await booking.ConfirmAsync(a,choice,Key,ct) is not { Status:ConfirmBookingStatus.Unavailable, Receipt:null } ||
            await booking.ConfirmObservedAsync(a,current,Key,ct) is not { Phase:ConfirmBookingPhase.ReceiptMismatch } ||
            await recovery.LookupAsync(a,choice,Key,ct) is not { Status:ConfirmationLookupStatus.Indeterminate, Receipt:null } ||
            (await recovery.LookupAsync(b,choice,Key,ct)).Receipt != oldB ||
            await recovery.LookupAsync(a,current,Key,ct) is not { Status:ConfirmationLookupStatus.Indeterminate, Receipt:null } ||
            await recovery.LookupAsync(revoked,choice,Key,ct) is not { Status:ConfirmationLookupStatus.Unavailable, Receipt:null })
            throw new ProofFailure("Wrong service receipt after a rule change.");
        // Check the independently staged document as well as a fresh lookup using just the intent.
        var price = Original;
        var second = alternative ?? throw new ProofFailure("Missing alternative selection.");
        // Simulate response loss. Only the displayed selection goes into recovery, never oldA or the payload.
        var claim = Offers.DisplayedClaim;
        var replaced = claim with { QuoteId = second.Source.Offer.Price.Id };
        var shifted = claim with { Window = new(claim.Window.Start.ToUniversalTime(), claim.Window.End) };
        var recovered = await RecoverAsync(a, ct);
        if (recovered is not { Status: ConfirmationLookupStatus.Confirmed, Price: { } recoveredPrice } ||
            recovered.Receipt != oldA ||
            await recovery.LookupPricedAsync(a, choice, Key, replaced, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await recovery.LookupPricedAsync(a, choice, Key, shifted, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await recovery.LookupPricedAsync(b, choice, Key, claim, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await recovery.LookupPricedAsync(a, current, Key, claim, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await recovery.LookupPricedAsync(revoked, choice, Key, claim, ct) is not
                { Status: ConfirmationLookupStatus.Unavailable, Receipt: null, Price: null })
            throw new ProofFailure("Priced recovery lost the original selection or disclosed a partial result.");
        var reference = new ServicePriceReference(oldA, price.Checksum);
        var history = await recovery.ReadPriceAsync(a, choice, Key, reference, price.Payload, ct);
        var stored = await recovery.ReadStoredPriceAsync(a, choice, Key, ct);
        if (history is null || stored is null || !stored.Slices.SequenceEqual(history.Slices) ||
            !recoveredPrice.Slices.SequenceEqual(history.Slices) ||
            recoveredPrice with { Slices = history.Slices } != history ||
            stored with { Slices = history.Slices } != history ||
            await recovery.ReadStoredPriceAsync(b, choice, Key, ct) is not null ||
            await recovery.ReadStoredPriceAsync(a, current, Key, ct) is not null ||
            await recovery.ReadStoredPriceAsync(revoked, choice, Key, ct) is not null)
            throw new ProofFailure("Stored price did not match the exact authorized service receipt.");
        if (history is not { MinorUnits: 1100, BaseMinorUnits: 1100, DiscountMinorUnits: null,
                Currency: "XXX", Publication: 1, Zone: "Europe/Berlin",
                Slices: [{ MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 1800 }] } ||
            !history.Start.EqualsExact(choice.Start.ToOffset(TimeSpan.FromHours(1))) ||
            await recovery.ReadPriceAsync(a, choice, Key, new(oldA, second.Checksum), second.Payload, ct) is not null ||
            await recovery.ReadPriceAsync(a, choice, Key, reference with { Receipt = oldB }, price.Payload, ct) is not null ||
            await recovery.ReadPriceAsync(b, choice, Key, reference with { Receipt = oldB }, price.Payload, ct) is not null ||
            await recovery.ReadPriceAsync(revoked, choice, Key, reference, price.Payload, ct) is not null)
            throw new ProofFailure("Historical price lost its receipt, account, original rates or local time.");
        Console.WriteLine("D5 price history: original 1100 and two rates after reload, wrong receipt, club and revoked session denied, in-memory payload.");
        var berlin = new PricedReceipt(oldA, claim, stored);
        var evidence = ReceiptEvidence(berlin, west, oldB);
        // Negative controls leave both totals unchanged. In particular a lost
        // legacy snapshot or a different West rate must affect the comparison.
        var rate = west.Price.Slices.Single();
        var changed = west.Price with { Slices = [rate with { MinorUnitsPerHour = rate.MinorUnitsPerHour + 1 }] };
        if (ReceiptEvidence(berlin, west with { Price = changed }, oldB) == evidence ||
            ReceiptEvidence(berlin, west with { Displayed = west.Displayed with { QuoteId = claim.QuoteId } }, oldB) == evidence ||
            ReceiptEvidence(berlin, west, oldB with { Snapshot = Guid.Empty }) == evidence ||
            ReceiptEvidence(berlin with { Displayed = shifted }, west, oldB) == evidence)
            throw new ProofFailure("Incomplete D5 receipt comparison.");
        Console.WriteLine(evidence);
        Console.WriteLine("D5 stored price: lost response recovered with exact receipt and document, wrong offset, offer, edition, club and session revoked during tenant wait denied.");
        Console.WriteLine("D5 service times: A list, B stepped range, 45 min plus separate court and coach buffers, " +
            "new edition denied old key, original receipts recovered with writes blocked.");
    }
}
