using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Api.Modules.Schedule.AvailabilityDecision;

namespace MiGO.Schedule.ReadProbe;

internal static class BookingAvailabilityReadProof
{
    // Fixed synthetic handles allow the restarted process to reproduce both denials independently.
    internal static readonly Guid RevokedBridge = Id(5, 706), RevokedLookup = Id(5, 716);
    private static readonly Guid Venue = Id(2, 1), OtherVenue = Id(2, 2), Court = Id(3, 1), OtherCourt = Id(3, 2);
    private static readonly ConfirmResource Coach = new(Id(3, 3), 0, 0);
    private static readonly VerifiedVenueCalendarContext A = new("fixture-a", new(Id(5, 6), new(Id(1, 1), Id(3, 6))));
    private static readonly VerifiedVenueCalendarContext B = new("fixture-b", new(Id(5, 16), new(Id(1, 2), Id(3, 6))));
    private static readonly DateTimeOffset Day = new(2044, 1, 15, 0, 0, 0, TimeSpan.Zero);

    private static Guid Id(int family, int number) => Guid.Parse($"{family}0000000-0000-0000-0000-{number:D12}");
    private static BookingWindow Slot(double from, double until) =>
        new(Venue, new(Court, 0, 0), null, Day.AddHours(from), Day.AddHours(until));

    internal static async Task CheckSharedCoachAsync(IBookingAvailability reader, CancellationToken ct)
    {
        // Before the intentionally malformed final publications, only A1 has a booking.
        var second = Slot(8, 9) with { Venue = OtherVenue, Court = new(OtherCourt, 0, 0) };
        if (await reader.ReadAsync(A, second, ct) != Eligible ||
            await reader.ReadAsync(A, second with { Coach = Coach }, ct) != Occupied ||
            await reader.ReadAsync(B, Slot(8, 9) with { Coach = Coach }, ct) != Eligible)
            throw new ProofFailure("D5 shared coach scope mismatch.");
    }

    internal static async Task CompareAsync(NpgsqlDataSource resolver, NpgsqlDataSource reader,
        string run, CancellationToken ct)
    {
        IBookingAvailability service = new PostgresBookingAvailability(resolver, reader);
        var pid = await EffectiveAvailabilityD5Proof.CleanAsync(reader, run, ct);
        var free = Slot(10, 10.5);
        var last = Slot(0, 1) with { Start = Day.AddMinutes(256.5), End = Day.AddMinutes(257) };
        var first = Slot(7, 8);
        var one = TimeSpan.FromTicks(10);
        (VerifiedVenueCalendarContext Context, BookingWindow Request, AvailabilityDecision Expected)[] cases =
        [
            (A, first, Eligible),
            (A, first with { End = first.End + one }, Occupied),
            (A, first with { Court = first.Court with { After = 1 } }, Occupied),
            (A, Slot(9, 9.5), Occupied),
            (B, Slot(9, 9.5), Eligible),
            (A, Slot(9.5, 10), Break),
            (A, free with { End = free.Start + one }, Eligible),
            (A, Slot(11, 11.25), ClosedException),
            (A, Slot(6, 7), OutsideHours),
            (A, Slot(22, 24), OutsideHorizon),
            (A, free with { Coach = Coach }, Unavailable), // incomplete coach in A1 revision 7
            (A, free with { Venue = OtherVenue, Court = new(OtherCourt, 0, 0) }, Unavailable), // 257 windows
            (B, Slot(0, 1) with { End = Day.AddMinutes(256) }, Occupied),
            (B, Slot(0, 1) with { End = Day.AddMinutes(257) }, Unavailable),
            (B, last, Eligible),
            (B, last with { Coach = Coach with { Before = 255 * 60 + 30 } }, Occupied),
            (B, last with { Coach = Coach with { Before = 256 * 60 + 30 } }, Unavailable),
            (B, Slot(18, 19), Occupied),
            (B, Slot(19, 20), Eligible),
            (A with { RegisteredPublicId = B.RegisteredPublicId }, first, Unavailable),
            (B with { Session = B.Session with { SessionId = A.Session.SessionId } }, first, Unavailable),
            (A with { Session = A.Session with { SessionId = RevokedBridge } }, first, Unavailable),
            (A with { Session = A.Session with { SessionId = RevokedLookup } }, Slot(8, 9), Unavailable),
            (A, Slot(8, 9), Occupied),
            (B, Slot(8, 9), Occupied),
            // Both types must match before the first resource reveals a decision.
            (B, last with { Coach = Coach }, Eligible),
            (B, last with { Court = Coach }, Unavailable),
            (B, last with { Court = Coach, Coach = last.Court }, Unavailable),
            (B, Slot(8, 9) with { Court = Coach }, Unavailable),
            (A, Slot(8, 9) with { Coach = new(OtherCourt, 0, 0) }, Unavailable),
            (A, Slot(11, 11.25) with { Coach = new(OtherCourt, 0, 0) }, Unavailable),
            (A, first with { Venue = OtherVenue }, Unavailable),
            (A, first with { Court = new(Id(3, 4), 0, 0) }, Unavailable),
            (A, first, Eligible)
        ];
        for (var index = 0; index < cases.Length; index++)
        {
            var (context, request, expected) = cases[index];
            var decision = await service.ReadAsync(context, request, ct);
            if (decision != expected)
                throw new ProofFailure($"D5 case {index+1}: expected {expected}, observed {decision}.");
            if (await EffectiveAvailabilityD5Proof.CleanAsync(reader, run, ct) != pid)
                throw new ProofFailure("D5 reader backend changed.");
        }
        Console.WriteLine($"D5 advisory: {cases.Length} exact decisions on one clean backend.");
    }

    // New process. No live book, price bytes, checksum, generated receipt IDs or publisher connection.
    private static async Task ReadOriginalPriceAsync(PostgresBookingConfirm service, IServiceHistoryAccess history,
        NpgsqlDataSource reader, CancellationToken ct)
    {
        var revoked = A with { Session = A.Session with { SessionId = RevokedLookup } };
        var booking = await ServiceBookingHistoryProof.FindAsync(history, A, B, revoked, ct);
        var directory = ServiceHistoryCatalogProof.Open(history);
        var catalog = await ServiceHistoryCatalogProof.CaptureAsync(history, A, B, revoked, booking, ct);
        var digest = Environment.GetEnvironmentVariable("MIGO_D5_ORDER_DIGEST")
            ?? throw new ProofFailure("Missing D5 order backup evidence.");
        await HistoryOrderProcess.RecoverAsync(history, HistoryOrderProcess.BackupFile(), digest,
            fresh => ServiceHistoryCatalogProof.CheckPublishedAsync(fresh, catalog, A, B, revoked, ct));
        IServicePriceLookup prices = service;
        var original = new ConfirmBookingCommand(Venue, new(Court,300,600), new(Coach.Id,120,180),
            Day.AddHours(8).AddMinutes(5),Day.AddHours(8).AddMinutes(50),"fixture-d5-confirmed")
        {
            Service = new BookingServiceVersion(Id(4,21), Id(4,22)), ExpectedPublication = 1
        };
        var price = await prices.ReadStoredPriceAsync(A, original, ct);
        var edge = Day.AddHours(8).AddMinutes(30);
        if (price is not { MinorUnits: 1100, BaseMinorUnits: 1100, DiscountMinorUnits: null,
                Currency: "XXX", Publication: 1, Zone: "Europe/Berlin",
                Slices: [{ MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 1800 }] } ||
            price.PlanId != Id(4,24) || price.TariffVersionId != Id(4,25) ||
            price.Slices[0].Window != new ScheduleWindow(original.Start, edge) ||
            price.Slices[1].Window != new ScheduleWindow(edge, original.End) ||
            price.IssuedAt != original.Start.AddHours(-2) || price.CheckedAt != price.IssuedAt ||
            price.ExpiresAt != original.Start.AddHours(-1) ||
            !price.Start.EqualsExact(original.Start.ToOffset(TimeSpan.FromHours(1))) ||
            !price.End.EqualsExact(original.End.ToOffset(TimeSpan.FromHours(1))) ||
            await prices.ReadStoredPriceAsync(B, original, ct) is not null ||
            await prices.ReadStoredPriceAsync(revoked, original, ct) is not null ||
            await prices.ReadStoredPriceAsync(A, original with { Venue = OtherVenue }, ct) is not null ||
            await prices.ReadStoredPriceAsync(A, original with { End = original.End.AddTicks(10) }, ct) is not null ||
            await prices.ReadStoredPriceAsync(A, original with { Key = "fixture-d5-pause" }, ct) is not null ||
            await prices.ReadStoredPriceAsync(A, original, ct) is not { } again ||
            again.QuoteId != price.QuoteId || again.TariffVersionId != price.TariffVersionId)
            throw new ProofFailure("D5 restored service price mismatch.");
        var west = original with
        {
            Key = "fixture-d5-west", Start = original.Start.AddHours(6), End = original.End.AddHours(6)
        };
        var other = await prices.ReadStoredPriceAsync(B, west, ct);
        if (other is not { MinorUnits: 1800, BaseMinorUnits: 1950, DiscountMinorUnits: 150,
                Currency: "XXX", Publication: 1, Zone: "UTC", Slices: [{ MinorUnitsPerHour: 2600 }] } ||
            other.QuoteId == price.QuoteId || other.PlanId != Id(4,26) || other.TariffVersionId != Id(4,25) ||
            !other.Start.EqualsExact(west.Start) || !other.End.EqualsExact(west.End) ||
            other.IssuedAt != west.Start.AddHours(-2) || other.CheckedAt != other.IssuedAt ||
            other.ExpiresAt != other.IssuedAt.AddMinutes(5) ||
            other.Slices[0].Window != new ScheduleWindow(west.Start, west.End) ||
            await prices.ReadStoredPriceAsync(A, west, ct) is not null)
            throw new ProofFailure("D5 restored West price mismatch.");
        var westClaim = new QuoteClaim(other.QuoteId, new(west.Start, west.End), "XXX", 1800);
        if (await prices.LookupPricedAsync(B, west, westClaim, ct) is not
                { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } westReceipt, Price: { } westPrice } ||
            westReceipt.Booking != catalog.West.Booking || !westPrice.Slices.SequenceEqual(other.Slices) ||
            westPrice with { Slices = other.Slices } != other ||
            await prices.LookupPricedAsync(B, west, westClaim with { MinorUnits = 1950 }, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await prices.LookupPricedAsync(B, west, westClaim with { QuoteId = price.QuoteId }, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null })
            throw new ProofFailure("D5 restored West receipt or quote mismatch.");
        // A missing price alone does not prove that the older v2 booking survived.
        // Recover its own receipt through D4, then search the priced directory by that ID.
        IBookingConfirmationLookup lookup = service;
        if (await lookup.LookupAsync(B, original, ct) is not
                { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } legacy } ||
            legacy.Booking == Guid.Empty || legacy.Booking == booking || legacy.Booking == westReceipt.Booking ||
            await history.FindAsync(B, new ServiceHistoryQuery(Venue, legacy.Booking, null, null), ct) is not null ||
            await history.FindAsync(A, new ServiceHistoryQuery(Venue, legacy.Booking, null, null), ct) is not null)
            throw new ProofFailure("D5 restored legacy booking missing or assigned a price.");
        // No ID is passed to the restored process. Exercise repeatability with the recovered ID.
        // The independent comparison with the actual displayed claim runs on the source database.
        var local = TimeSpan.FromHours(1);
        var claim = new QuoteClaim(price.QuoteId, new(original.Start.ToOffset(local), original.End.ToOffset(local)),
            "XXX", 1100);
        var shifted = claim with { Window = new(claim.Window.Start, original.End) };
        var first = await prices.LookupPricedAsync(A, original, claim, ct);
        if (first is not { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } receipt, Price: { } found } ||
            receipt.Booking != booking || !found.Slices.SequenceEqual(price.Slices) || found with { Slices = price.Slices } != price ||
            await prices.LookupPricedAsync(A, original, claim with { MinorUnits = 1101 }, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await prices.LookupPricedAsync(A, original, shifted, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await prices.LookupPricedAsync(A, original, claim with { QuoteId = Guid.Empty }, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await prices.LookupPricedAsync(B, original, claim, ct) is not
                { Status: ConfirmationLookupStatus.Indeterminate, Receipt: null, Price: null } ||
            await prices.LookupPricedAsync(revoked, original, claim, ct) is not
                { Status: ConfirmationLookupStatus.Unavailable, Receipt: null, Price: null } ||
            await prices.LookupPricedAsync(A, original, claim, ct) is not
                { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } same, Price: { } repeat } ||
            same != receipt || repeat.QuoteId != price.QuoteId)
            throw new ProofFailure("D5 restored priced receipt mismatch.");
        // Keep the blind comparison with the source. Only the displayed fields and resource IDs
        // go into this read. Neither service rules nor a receipt, price document or buffers are inputs.
        var submitted = new SubmittedServiceChoice(
            new(Venue, new(Id(4,21), Id(4,22)), Court, Coach.Id, claim.Window.Start, 45),
            "fixture-d5-confirmed", claim);
        var matched = await ServiceBookingProof.CheckSelectionRecoveryAsync(service, submitted, Guid.NewGuid(), A, B,
            revoked, ct);
        if (matched.Receipt != receipt || matched.Price is not { } exact || !found.Slices.SequenceEqual(exact.Slices) ||
            exact with { Slices = found.Slices } != found)
            throw new ProofFailure("Selection without the catalog did not match the restored price.");
        // Rebuild the tab reply from the restored database. No original document, storage ID or
        // expected fingerprint is available to this process. Compare in the controller after exit.
        var document = ServiceChoiceDocument.Encode(submitted) ??
            throw new ProofFailure("The restored selection did not encode.");
        var westDocument = ServiceChoiceDocument.Encode(new(submitted.Selection with { Start = west.Start },
            west.Key, westClaim)) ?? throw new ProofFailure("The restored West lesson did not encode.");
        await ServiceBookingProof.CheckWestLookupAsync(service, B, A, westDocument, westReceipt.Booking, ct);
        await CheckRestoredCalculationsAsync(service, revoked, document, westDocument, receipt.Booking,
            westReceipt.Booking, claim.QuoteId, westClaim.QuoteId, ct);
        var reply = await ServiceChoiceDocument.CheckAsync(service, A, document, ct);
        if (reply != "{\"booking\":\"" + receipt.Booking + "\",\"choice\":" + document + "}" ||
            await ServiceChoiceDocument.CheckAsync(service, B, document, ct) is not null ||
            await ServiceChoiceDocument.CheckAsync(service, revoked, document, ct) is not null)
            throw new ProofFailure("The restored tab reply was incorrect or crossed an access boundary.");
        var partition = CalendarPartition.For(new(new(A.Session.Scope.TenantId, RoleScopeKind.Venue, Venue),
            A.Session.Scope.AccountId));
        var tab = System.Text.Encoding.UTF8.GetBytes($"D5/tab/v1\n{partition:D}\n{reply}");
        var berlin = new ServiceBookingProof.PricedReceipt(receipt, claim, exact);
        var afternoon = new ServiceBookingProof.PricedReceipt(westReceipt, westClaim, westPrice);
        var westChoice = new SubmittedServiceChoice(submitted.Selection with { Start = westClaim.Window.Start },
            west.Key, westClaim);
        await CheckIdentityAsync(prices, service, history, A, B, original, submitted, receipt.Booking, ct);
        await CheckIdentityAsync(prices, service, history, B, A, west, westChoice, westReceipt.Booking, ct);
        await ServiceBookingProof.CheckAlternatingAsync(service, A, B, submitted, berlin, westChoice, afternoon, ct);
        await ServiceBookingHistoryProof.CheckPlansAsync(reader, A, booking, ct);
        await ServiceBookingHistoryProof.CheckPlansAsync(reader, B, westReceipt.Booking, ct,
            ServiceBookingHistoryProof.WestTime);
        Console.WriteLine(ServiceBookingProof.ReceiptEvidence(berlin, afternoon, legacy));
        Console.WriteLine("D5 tab evidence: " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(tab)));
        Console.WriteLine(catalog.Evidence);
        Console.WriteLine("D5 restored price: original 1100, two exact rate windows, stable receipt and quote, wrong offset and mismatches denied, both clubs denied mismatched D2 route, account and session by price, selection, ID and time, read only.");
        Console.WriteLine("D5 restored choice: matched the original receipt without service configuration or supplied buffers, read only.");
        Console.WriteLine("D5 restored history: original booking found by court time before reading the known key, exact ID and price matched before and after the same court reorder, B at 1800 with one exact UTC window, distinct B v2 receipt without price, B/A/B exact, swapped quotes denied, 12 scoped plans with both common buffer edges and overflow limits, read only.");
        Console.WriteLine("D5 restored orders: separate archive reopened A4 B1 after publisher exit, both receipts by time and ID, previous key and revoked session denied.");
        Console.WriteLine(await ServiceHistoryCatalogProof.MeasureAsync(directory, A, catalog, ct));
    }

    // Keep the correct key, display, court and booking. Vary only one part of the D2 context.
    // A missing receipt is not an access denial for a valid selection.
    private static async Task CheckIdentityAsync(IServicePriceLookup prices, IServiceSelectionLookup selections,
        IServiceBookingHistory history, VerifiedVenueCalendarContext actor, VerifiedVenueCalendarContext other,
        ConfirmBookingCommand command, SubmittedServiceChoice choice, Guid booking, CancellationToken ct)
    {
        var session = actor.Session;
        VerifiedVenueCalendarContext[] mismatches =
        [
            actor with { RegisteredPublicId = other.RegisteredPublicId },
            actor with { Session = session with { Scope = session.Scope with { AccountId = Id(3, 7) } } },
            actor with { Session = session with { SessionId = other.Session.SessionId } }
        ];
        var byId = new ServiceHistoryQuery(Venue, booking, null, null);
        var byTime = new ServiceHistoryQuery(Venue, null, Court, choice.Displayed.Window.Start);
        foreach (var wrong in mismatches)
        {
            if (await prices.ReadStoredPriceAsync(wrong, command, ct) is not null ||
                await prices.LookupPricedAsync(wrong, command, choice.Displayed, ct) is not
                    { Status: ConfirmationLookupStatus.Unavailable, Price: null, Receipt: null } ||
                await selections.LookupSelectionAsync(wrong, choice, ct) is not
                    { Status: ConfirmationLookupStatus.Unavailable, Price: null, Receipt: null } ||
                await history.FindAsync(wrong, byId, ct) is not null ||
                await history.FindAsync(wrong, byTime, ct) is not null)
                throw new ProofFailure("Restored receipt did not reject a mismatched D2 identity.");
        }
        var found = await history.FindAsync(actor, byTime, ct);
        if (found?.Booking != booking || found.MinorUnits != choice.Displayed.MinorUnits ||
            await history.FindAsync(actor, byId, ct) != found)
            throw new ProofFailure("Restored receipt became unavailable after a denied lookup.");
    }

    // Test the receipt projection with the same D2 reader as the private cabinet.
    // Reconstruct just the displayed selection, with no live rates or in-memory review.
    private static async Task CheckRestoredCalculationsAsync(IServiceSelectionLookup lookup,
        VerifiedVenueCalendarContext revoked, string document, string westDocument,
        Guid booking, Guid westBooking, Guid quote, Guid westQuote, CancellationToken ct)
    {
        ServiceLessonOrder.Attempt Attempt(string key, string text, string name, string zone, Guid id,
            string start, string end, string amount) => new(Guid.NewGuid(), new byte[32],
            new(name, zone, 1, true, "XXX", [new(id, start, end, 45, amount)]), key, text);
        var berlin = Attempt("fixture-d5-confirmed", document, "Берлин", "Europe/Berlin", quote,
            "2044-01-15T09:05:00.000000+01:00", "2044-01-15T09:50:00.000000+01:00", "1100");
        var west = Attempt("fixture-d5-west", westDocument, "Запад", "UTC", westQuote,
            "2044-01-15T14:05:00.000000+00:00", "2044-01-15T14:50:00.000000+00:00", "1800");
        var first = await ServiceChoiceDocument.FindLessonAsync(lookup, A, Venue, berlin, ct);
        var second = await ServiceChoiceDocument.FindLessonAsync(lookup, B, Venue, west, ct);
        if (first?.Booking != booking || second?.Booking != westBooking ||
            first.Calculation is not { BasePrice: "1100", Discount: "0", Parts: [
                { DurationTicks: "15000000000", HourlyRate: "1200" },
                { DurationTicks: "12000000000", HourlyRate: "1800" }] } ||
            second.Calculation is not { BasePrice: "1950", Discount: "150", Parts: [
                { DurationTicks: "27000000000", HourlyRate: "2600" }] } ||
            await ServiceChoiceDocument.FindLessonAsync(lookup, revoked, Venue, berlin, ct) is not null ||
            await ServiceChoiceDocument.FindLessonAsync(lookup, A, Venue, west, ct) is not null ||
            await ServiceChoiceDocument.FindLessonAsync(lookup, B, Venue, berlin, ct) is not null ||
            await ServiceChoiceDocument.FindLessonAsync(lookup, A, OtherVenue, berlin, ct) is not null)
            throw new ProofFailure("Restored lesson breakdown mismatch or unauthorized disclosure.");
    }

    internal static async Task<int> RestoredAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var routeSecret = await Console.In.ReadLineAsync();
        var readSecret = await Console.In.ReadLineAsync();
        if (!StandSocket.IsPassword(routeSecret) || !StandSocket.IsPassword(readSecret))
            return 2;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", routeSecret!);
            await using var reader = PersistentBookingMoveProof.Source(socket, "migo_d4_writer", readSecret!, proveNoReset: true);
            await VerifyAsync(resolver, "migo_probe_resolver");
            await VerifyAsync(reader, "migo_d4_writer");
            await CompareAsync(resolver, reader, socket.Run, ct);
            var pid = await EffectiveAvailabilityD5Proof.CleanAsync(reader, socket.Run, ct);
            var lookup = new PostgresBookingConfirm(resolver, reader);
            var history = new PostgresServiceBookingHistory(resolver, reader);
            await ReadOriginalPriceAsync(lookup, history, reader, ct);
            var later = Day.AddHours(15).AddMinutes(35);
            var absent = new SubmittedServiceChoice(new(Venue, new(Id(4,21), Id(4,22)), Court, Coach.Id, later, 30),
                "fixture-d5-after-copy", new(Guid.NewGuid(), new(later, later.AddMinutes(30)), "XXX", 1150));
            await LessonJointRecovery.ReadAsync(new(B, Venue, "Администратор запада"), lookup, history, absent, ct);
            if (await EffectiveAvailabilityD5Proof.CleanAsync(reader, socket.Run, ct) != pid)
                throw new ProofFailure("D5 reader backend changed after price lookup.");
            await VerifyAsync(resolver, "migo_probe_resolver");
            await VerifyAsync(reader, "migo_d4_writer");
            return 0;

            async Task VerifyAsync(NpgsqlDataSource source, string role)
            {
                await using var connection = await source.OpenConnectionAsync(ct);
                await PersistentBookingMoveProof.IdentityAsync(connection, socket.Run, role, ct);
                await using var q = new NpgsqlCommand("""
                    SELECT current_setting('default_transaction_read_only')='on'
                       AND current_setting('transaction_read_only')='on'
                    """, connection);
                if (await q.ExecuteScalarAsync(ct) is not true)
                    throw new InvalidOperationException("Expected read-only role.");
            }
        }
        catch (Exception)
        {
            // No driver diagnostics, session facts or connection details leave this process.
            return 1;
        }
    }
}
