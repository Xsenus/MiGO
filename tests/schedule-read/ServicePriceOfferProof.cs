using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class ServicePriceOfferProof(BookingServiceTimes calendar, IBookingAvailability gate,
    BookingSelectionRequest choice, Guid planId)
{
    internal static readonly Guid Morning = Guid.Parse("40000000-0000-0000-0000-000000000024");
    internal static readonly Guid Afternoon = Guid.Parse("40000000-0000-0000-0000-000000000026");
    private static readonly Guid Page = Guid.Parse("40000000-0000-0000-0000-000000000027");
    private static readonly Guid Initial = Guid.Parse("40000000-0000-0000-0000-000000000025");

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly ServicePriceOffer.Reader reader = new(calendar, gate, new Clock(choice.Start.AddHours(-2)));
    private ServiceOfferBook? book;
    private TariffSource? publisher;
    private TariffSource.Replica? receiver;
    private ServiceStartView[]? saved;
    internal QuoteClaim DisplayedClaim => saved is [var view]
        ? new(view.QuoteId, new(view.Start, view.End), view.Currency, view.MinorUnits)
        : throw new ProofFailure("No price was displayed.");
    private readonly DateTimeOffset deadline = choice.Start.AddHours(-1);

    internal async ValueTask<long?> PreviewAsync(VerifiedVenueCalendarContext context, CancellationToken ct) =>
        (await reader.IssueAsync(context, choice, Terms(context, true), deadline, ct))?.Price.MinorUnits;

    internal async Task CheckPricesAsync(ServiceBooking booking, VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, bool occupied, CancellationToken ct)
    {
        if (book is null)
        {
            var first = Terms(a, true).Scope.Tariff;
            var other = Terms(b, false).Scope.Tariff;
            publisher = CreateSource(a, b, archiveCapacity: 5);
            receiver = TariffSource.Replica.Create([first, other], publisher);
            if (receiver is null || !receiver.Refresh(first) || !receiver.Refresh(other))
                throw new ProofFailure("Could not load the current price from the tariff publisher.");
            book = Open(booking, receiver.Reader);
        }
        if (!occupied)
        {
            // The real confirmed and restored quote comes from a page that also requested 90 minutes.
            saved = await book.SearchAsync(a, new(choice, 1, 1, [90]), Terms(a, true), deadline, ct);
            if (saved is not [{ MinorUnits: 1100, Zone: "Europe/Berlin" } only] ||
                only.End - only.Start != TimeSpan.FromMinutes(45))
                throw new ProofFailure("Expected one stored offer.");
        }
        var view = saved![0];
        var selected = choice with { Start = view.Start };
        var submitted = DisplayedClaim;
        var match = await book.CheckAsync(a, selected, Terms(a, true), submitted, ct);
        if ((occupied ? match is not null : match?.Price.Id != view.QuoteId) ||
            await book.CheckAsync(b, selected, Terms(b, false), submitted, ct) is not null ||
            await CreateBook(booking, a, b)
                .CheckAsync(a, selected, Terms(a, true), submitted, ct) is not null)
            throw new ProofFailure("Stored selection survived occupation, a club switch or process state loss.");

        var prices = booking.PricedStarts(new Clock(choice.Start.AddHours(-2)));
        var planA = Extended(a, true);
        var planB = Extended(b, false);
        await CheckDurationsAsync(booking, a, b, planA, planB, occupied, ct);
        await CheckDraftStartsAsync(booking, a, b, planA, planB, occupied, ct);
        var left = await prices.IssueAsync(a, choice, 5, 30, planA, deadline, ct);
        var right = await prices.IssueAsync(b, choice, 5, 30, planB, deadline, ct);
        long[] expected = occupied ? [1350] : [1100, 1350, 1350];
        if (left is null || right is not { Length: 5 } ||
            !left.Select(s => s.Offer.Price.MinorUnits).SequenceEqual(expected) ||
            right.Any(s => s.Offer.Price.MinorUnits != 1800) ||
            left.Concat(right).Select(s => s.Offer.Price.Id).Distinct().Count() != left.Length + right.Length ||
            await prices.IssueAsync(a, choice, 5, 30, planB, deadline, ct) is not null ||
            await prices.IssueAsync(b, choice, 5, 30, Terms(b, false), deadline, ct) is not null)
            throw new ProofFailure("Prices were mixed across starts, missing rates or clubs.");

        var picked = left[^1];
        var selection = choice with { Start = picked.Slot.Start };
        var claim = Claim(picked.Offer);
        if (await picked.CheckAsync(reader, a, selection, planA, claim, ct) != picked.Offer ||
            await picked.CheckAsync(reader, a, selection with { Start = selection.Start.ToUniversalTime() },
                planA, claim, ct) is not null ||
            await picked.CheckAsync(reader, b, selection, planB, claim, ct) is not null)
            throw new ProofFailure("Displayed time, operator or offer failed verification.");
        if (occupied)
        {
            Console.WriteLine("D5 durations: A 45 only before the break then none, B 30/45/60/90 at 1200/1800/2400/3600 both times, swapped choices denied, draft checked.");
            Console.WriteLine("D5 priced starts: A 1100/1350/1350 then 1350, B five at 1800, verified local selection.");
            Console.WriteLine("D5 draft starts: A 1350/1350/0 then 0, B 1800/1800/1800/1700/1500 both times, foreign route denied, live prices unchanged.");
        }

    }

    private ServicePriceTerms Extended(VerifiedVenueCalendarContext context, bool split)
    {
        var terms = Terms(context, split);
        var rates = terms.Version.Rates.ToArray();
        var last = rates[^1];
        rates[^1] = last with { Window = last.Window with { End = choice.Start.AddMinutes(165) } };
        var scope = terms.Scope.Tariff with { PlanId = Page };
        var tariff = TariffVersion.Create(scope, Initial, "XXX", rates)
            ?? throw new ProofFailure("Invalid page tariff.");
        return terms with { Scope = new(scope, terms.Scope.SubjectId), Version = tariff };
    }

    internal ServiceOfferBook ActiveBook => book ?? throw new ProofFailure("No operator book.");

    internal async Task<TariffArchiveProof.Transfer> CheckFutureRateAsync(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        IServiceSelectionLookup lookup, SubmittedServiceChoice submitted, ServiceDraftHistoryProof history,
        CancellationToken ct)
    {
        var terms = Terms(a, true);
        var scope = terms.Scope.Tariff;
        if (publisher is null || receiver is null || receiver.Reader.Read(scope) != publisher.Read(scope))
            throw new ProofFailure("The original booking and staff editor must use one publisher.");
        var other = await SelectAsync(ActiveBook, b, false, ct);
        var start = DisplayedClaim.Window.Start;
        var request = new RateChange(scope, 1, terms.Version.Id, "XXX",
            new(new(start.AddMinutes(10), start.AddMinutes(30)), 1950));
        var oldFree = request with { Replacement = new(new(start.AddMinutes(5), start.AddMinutes(10)), 0) };
        var oldPeak = request with { Replacement = new(new(start.AddMinutes(35), start.AddMinutes(45)), 3000) };
        var (edit, editor, owner, journal, pending, review) = CheckStaffPublication(publisher, request, other.Terms.Scope.Tariff,
            saved![0].Zone, a.Session, oldFree, oldPeak);
        var revised = edit.After.Active!;
        // Ten minutes at 1200, twenty at 1950 and fifteen at 1800. The booked slot stays occupied.
        var amount = TariffCalculator.Calculate(scope, revised, DisplayedClaim.Window).Amount;
        if (amount is not { MinorUnits: 1300, Slices: [{ MinorUnitsPerHour: 1200 },
                { MinorUnitsPerHour: 1950 }, { MinorUnitsPerHour: 1800 }] } ||
            edit.Replacements is not [var replacement] || amount.Slices[1] != replacement ||
            publisher.Read(scope) != edit.After ||
            TariffPublication.Decode(scope, 2, revised.Id, edit.After.Encode()) is not { Active: { } next } update ||
            ActiveBook.TrySynchronize(update) || receiver.Reader.Read(scope) is not null ||
            !receiver.Refresh(scope) || receiver.Reader.Read(scope) != edit.After ||
            await ActiveBook.SearchAsync(a, choice, 1, 1, terms, deadline, ct) is not null ||
            await ActiveBook.SearchAsync(a, choice, 1, 1, terms with { Version = next }, deadline, ct) is not [] ||
            (await other.CheckAsync(ct))?.Price.Id != other.View.QuoteId || other.View.MinorUnits != 1800)
            throw new ProofFailure("A future edit changed occupancy or another club's price.");
        // The next two windows belong to the same plan revision. A stale or foreign row rejects both.
        var free = oldFree with { Revision = 2, VersionId = revised.Id };
        var peak = oldPeak with { Revision = 2, VersionId = revised.Id };
        var foreign = other.Terms.Scope.Tariff;
        var conflict = review.Conflicts[0];
        TariffConflictDecision[] keep = [new(conflict, TariffConflictChoice.KeepPublished)];
        if (editor.ResolveChanges(owner, review, [], ct) is not null ||
            editor.ResolveChanges(owner, review, [new(conflict, TariffConflictChoice.UseRequested)], ct) is not
                { CurrentRevision: 2, KeptPublished: 0, Preview: { } alternate } ||
            await ServiceTariffPreview.ReadAsync(lookup, b, submitted, editor, owner, alternate, ct) is not null ||
            await ServiceTariffPreview.ReadAsync(lookup, a, submitted, editor, owner, alternate, ct) is not
                { History.BookedMinorUnits: 1100, Current.Amount.MinorUnits: 1300,
                  Proposed.Amount: { MinorUnits: 1250, Slices: [{ MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 0 },
                      { MinorUnitsPerHour: 1500 }, { MinorUnitsPerHour: 1800 }, { MinorUnitsPerHour: 3000 }] } } comparison)
            throw new ProofFailure("The alternative draft was not independently checked against the D5 receipt.");
        await history.CheckAsync(a, editor, owner, alternate, submitted, comparison, ct);
        if (editor.PreviewRates(owner, [free, peak with { Scope = foreign }]) is not null ||
            editor.PreviewRates(owner, [peak, request]) is not null ||
            editor.PreviewRates(owner, [peak, free]) is not { } manual ||
            editor.Publish(owner, pending) is not null ||
            editor.ReviewChanges(owner, pending, ct) is not
                { OriginalRevision: 1, CurrentRevision: 2, Conflicts.Count: 0, Preview: { } disjoint } ||
            editor.ResolveChanges(owner, review, keep, ct) is not
                { CurrentRevision: 2, KeptPublished: 1, Preview: { } batch } ||
            !disjoint.After.Active!.Rates.SequenceEqual(batch.After.Active!.Rates) ||
            !manual.After.Active!.Rates.SequenceEqual(batch.After.Active!.Rates) ||
            await ServiceTariffPreview.ReadAsync(lookup, a, submitted, editor, owner, pending, ct) is not null ||
            await ServiceTariffPreview.ReadAsync(lookup, b, submitted, editor, owner, batch, ct) is not null ||
            await ServiceTariffPreview.ReadAsync(lookup, a, submitted with { Key = "fixture-wrong-key" },
                editor, owner, batch, ct) is not null ||
            await ServiceTariffPreview.ReadAsync(lookup, a, submitted, editor, owner, batch, ct) is not
                { History: { BookedRevision: 1, BookedMinorUnits: 1100 },
                  CurrentRevision: 2, Current.Amount.MinorUnits: 1300,
                  Proposed.Amount: { MinorUnits: 1400, Slices.Count: 5 } } preview)
            throw new ProofFailure("The owner could not compare the two-window draft with its original receipt.");
        await history.CheckAsync(a, editor, owner, batch, submitted, preview, ct);
        if (batch.Before != edit.After || publisher.Read(scope) != edit.After || Rows(journal, scope).Length != 1 ||
            editor.Publish(owner, batch) != batch.After || editor.Publish(owner, batch) != batch.After ||
            editor.Publish(owner, alternate) is not null || editor.Publish(owner, disjoint) is not null ||
            editor.ResolveChanges(owner, review, keep, ct) is not null ||
            await ServiceTariffPreview.ReadAsync(lookup, a, submitted, editor, owner, alternate, ct) is not null ||
            editor.ReviewChanges(owner, batch, ct) is not null ||
            editor.ReviewChanges(owner, pending, ct) is not
                { Preview: null, Conflicts: [{ FirstChangedRevision: 3 }, { FirstChangedRevision: 3 }] } ||
            await ServiceTariffPreview.ReadAsync(lookup, a, submitted, editor, owner, batch, ct) is not null ||
            publisher.Read(scope) != batch.After || Rows(journal, scope) is not
                [{ Sequence: 1 }, { Sequence: 2, Kind: StandAuditKind.TariffVersionChanged }] ||
            Rows(journal, foreign) is not [])
            throw new ProofFailure("A two-window edit split the revision, authorization or audit.");

        // 5 minutes at 1200, 5 free, 20 at 1950, 5 at 1800, 10 at 3000.
        if (TariffPublication.Decode(scope, 3, batch.After.Active!.Id, batch.After.Encode())
                is not { Active: { } latest } combined ||
            TariffCalculator.Calculate(scope, latest, DisplayedClaim.Window).Amount is not
                { MinorUnits: 1400, Slices: [{ MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 0 },
                    { MinorUnitsPerHour: 1950 }, { MinorUnitsPerHour: 1800 }, { MinorUnitsPerHour: 3000 }] } ||
            ActiveBook.TrySynchronize(combined) || ActiveBook.TrySynchronize(update) ||
            !receiver.Refresh(scope) || receiver.Reader.Read(scope) != batch.After ||
            await ActiveBook.SearchAsync(a, choice, 1, 1, terms with { Version = next }, deadline, ct) is not null ||
            await ActiveBook.SearchAsync(a, choice, 1, 1, terms with { Version = latest }, deadline, ct) is not [] ||
            (await other.CheckAsync(ct))?.Price.MinorUnits != 1800)
            throw new ProofFailure("A combined rate change exposed a partial tariff or freed the booked slot.");
        // Only minutes 10..30 are taken from revision 1. Keep the free and peak rates from 3.
        // This is a staff preview, not a change to the live tariff or the stored receipt.
        if (editor.InspectPublished(owner) is not { } displayed ||
            editor.PreviewFromHistory(owner, displayed, 1, request.Replacement.Window, ct) is not
                { Historical.MinorUnits: 450, Current.MinorUnits: 650, Proposed.MinorUnits: 450,
                    Preview: { } correction } ||
            correction.Replacements is not [{ MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 1800 }] ||
            await ServiceTariffPreview.ReadAsync(lookup, b, submitted, editor, owner, correction, ct) is not null ||
            await ServiceTariffPreview.ReadAsync(lookup, a, submitted, editor, owner, correction, ct) is not
                { History: { BookedRevision: 1, BookedMinorUnits: 1100 },
                  CurrentRevision: 3, Current.Amount.MinorUnits: 1400,
                  Proposed.Amount: { MinorUnits: 1200, Slices: [{ MinorUnitsPerHour: 1200 },
                      { MinorUnitsPerHour: 0 }, { MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 1800 },
                      { MinorUnitsPerHour: 1800 }, { MinorUnitsPerHour: 3000 }] } } restored)
            throw new ProofFailure("Restoring a future rate from history changed another window or the agreed price.");
        await history.CheckAsync(a, editor, owner, correction, submitted, restored, ct);
        if (publisher.Read(scope) != batch.After || Rows(journal, scope).Length != 2 ||
            (await other.CheckAsync(ct))?.Price.MinorUnits != 1800)
            throw new ProofFailure("A history preview affected the active plan, audit or neighboring club.");
        if (publisher.Capture(scope) is not { Manifest.Revision: 3 } active ||
            active.Manifest.Version != latest.Id || ActiveBook.TryPublishTariff(scope, 3, null) ||
            !publisher.TryPublish(scope, 3, null) || publisher.Read(scope) is not { Revision: 4, Active: null } pause ||
            ActiveBook.TrySynchronize(pause) || !receiver.Refresh(scope) || receiver.Reader.Read(scope) != pause ||
            publisher.Capture(scope) is not { } stopped ||
            publisher.Capture(foreign) is not { Manifest.Revision: 1 } neighbor)
            throw new ProofFailure("Only the shared publication may suspend the selected tariff.");
        await history.CheckPausedAsync(a, b, editor, owner, submitted, ct);
        if (editor.Publish(owner, correction) is not null ||
            editor.PreviewFromHistory(owner, displayed, 1, request.Replacement.Window, ct) is not null ||
            Rows(journal, scope).Length != 2 || publisher.Read(scope) != pause)
            throw new ProofFailure("Reading published rates changed a paused plan or the audit.");
        return new(active, stopped, neighbor);
    }

    // Resume only the paused synthetic A plan after its offline snapshots have
    // been taken. The new split keeps the exact 1100 total (600 + 500).
    internal TariffArchive ResumeWithSameTotal(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b)
    {
        var scope = Terms(a, true).Scope.Tariff;
        var foreign = Terms(b, false).Scope.Tariff;
        var window = DisplayedClaim.Window;
        var edge = window.Start.AddMinutes(25);
        var revised = TariffVersion.Create(scope, Guid.NewGuid(), "XXX",
            [new(new(window.Start, edge), 1440), new(new(edge, window.End), 1500)]);
        if (publisher is null || receiver is null || revised is null ||
            publisher.Read(foreign) is not { Revision: 1 } neighbor ||
            publisher.Read(scope) is not { Revision: 4, Active: null } ||
            !publisher.TryPublish(scope, 4, revised) || !receiver.Refresh(scope) ||
            receiver.Reader.Read(scope)?.Active != revised || publisher.Read(foreign) != neighbor ||
            TariffCalculator.Calculate(scope, revised, window).Amount is not { MinorUnits: 1100 } ||
            publisher.Capture(scope) is not { Manifest.Revision: 5 } resumed)
            throw new ProofFailure("Could not resume only A with the same total and different rates.");
        return resumed;
    }

    // Both plans have the same version ID, currency and total for B. Only the
    // actual afternoon publisher can explain the submitted afternoon booking.
    internal async Task CheckWestDraftAsync(VerifiedVenueCalendarContext b, IServiceSelectionLookup lookup,
        SubmittedServiceChoice submitted, TariffSource afternoon, ServiceDraftHistoryProof history,
        Guid booking, CancellationToken ct)
    {
        var earlier = publisher ?? throw new ProofFailure("Missing morning publisher.");
        var morning = Terms(b, false).Scope.Tariff;
        var staff = new TariffOperator(b.Session, new(morning.TenantId, RoleScopeKind.Venue, morning.VenueId),
            StandRole.VenueAdmin);
        var clock = new Clock(choice.Start.AddHours(-2));
        var sessions = new StandIdentityBoundary(clock, [new(b.Session, clock.Now.AddHours(-1), clock.Now.AddHours(1))],
            [b.Session.Scope], []);
        var journal = new StandAuditJournal([morning.TenantId], clock, 4, 4096);
        foreach (var (rates, plan) in new[] { (earlier, morning), (afternoon, morning with { PlanId = Afternoon }) })
        {
            var admin = new VenueTariffEditor(plan, rates, sessions, journal);
            var policy = new VenueTariffAccess(plan, 1, TimeZoneInfo.Utc, true,
                [new(staff.SelectedVenue, b.Session.Scope.AccountId, staff.Role, true, StandPermit.ChangeTariff)],
                SameDay: true);
            if (rates.Read(plan) is not { Revision: 1, Active: { Rates: [var rate] } version } head ||
                version.Id != Initial || rate.MinorUnitsPerHour != (plan == morning ? 2400 : 2600))
                throw new ProofFailure("Missing West rate.");
            var edit = new RateChange(plan, 1, version.Id, version.Currency, rate with { MinorUnitsPerHour = 2000 });
            if (!admin.TryRefresh(policy) || admin.Preview(staff, edit) is not null ||
                !admin.TryRefresh(policy with { Revision = 2, AdminEdit = true }) ||
                admin.Preview(staff, edit) is not { } draft)
                throw new ProofFailure("Missing explicit venue grant for West.");
            var preview = await ServiceTariffPreview.ReadAsync(lookup, b, submitted, admin, staff, draft, ct);
            if (plan == morning ? preview is not null :
                preview is not { History: { BaseMinorUnits: 1950, DiscountMinorUnits: 150, BookedMinorUnits: 1800 },
                    Current.Amount.MinorUnits: 1950,
                    Proposed.Amount.MinorUnits: 1500, CurrentRevision: 1 })
                throw new ProofFailure("Wrong West plan in the draft comparison.");
            await history.CheckAsync(b, admin, staff, draft, submitted, preview, ct,
                (booking, choice.Start.ToUniversalTime()));
            if (rates.Read(plan) != head || Rows(journal, plan).Length != 0)
                throw new ProofFailure("A draft comparison published a tariff.");
        }
    }

    // An additional in-memory tariff assignment is required for the selected D2 session.
    private static (VenueTariffEditor.Draft, VenueTariffEditor, TariffOperator, StandAuditJournal,
        VenueTariffEditor.Draft, TariffDraftReview)
        CheckStaffPublication(TariffSource publisher, RateChange request, TariffScope other, string zone,
            StandSessionSelection author, RateChange free, RateChange peak)
    {
        var scope = request.Scope;
        var clock = new Clock(request.Replacement.Window.Start.ToUniversalTime().AddHours(-2));
        TariffOperator Staff(Guid tenant, StandRole role) => new(new(Guid.NewGuid(), new(tenant, Guid.NewGuid())),
            new(tenant, RoleScopeKind.Venue, scope.VenueId), role);
        var owner = new TariffOperator(author, new(scope.TenantId, RoleScopeKind.Venue, scope.VenueId),
            StandRole.ClubOwner);
        var admin = Staff(scope.TenantId, StandRole.VenueAdmin);
        var foreign = Staff(other.TenantId, StandRole.ClubOwner);
        TariffOperator[] staff = [owner, admin, foreign];
        var sessions = new StandIdentityBoundary(clock, staff.Select(s =>
                new StandSessionFact(s.Session, clock.Now.AddHours(-1), clock.Now.AddHours(1))),
            staff.Select(s => s.Session.Scope), []);
        var journal = new StandAuditJournal([scope.TenantId, other.TenantId], clock, 4, 4096);
        var editor = new VenueTariffEditor(scope, publisher, sessions, journal);
        var policy = new VenueTariffAccess(scope, 1, TimeZoneInfo.FindSystemTimeZoneById(zone), true,
            [new(new(scope.TenantId, RoleScopeKind.Tenant), owner.Session.Scope.AccountId, owner.Role, true,
                StandPermit.ChangeTariff),
             new(new(scope.TenantId, RoleScopeKind.Venue, scope.VenueId), admin.Session.Scope.AccountId, admin.Role, true,
                StandPermit.ChangeTariff)]);
        if (!editor.TryRefresh(policy) || editor.Preview(owner, request) is not null ||
            !editor.TryRefresh(policy with { Revision = 2, SameDay = true }) ||
            editor.Preview(admin, request) is not null ||
            !editor.TryRefresh(policy with { Revision = 3, SameDay = true, AdminEdit = true }) ||
            editor.Preview(owner with { SelectedVenue = default }, request) is not null ||
            editor.Preview(foreign, request) is not null || editor.Preview(owner, request with { Scope = other }) is not null ||
            editor.Preview(admin, request) is not { } denied || editor.Preview(owner, request) is not { } edit)
            throw new ProofFailure("Wrong staff or day accepted for tariff editing.");
        // Two other open drafts still reference revision 1. Only one is disjoint.
        var overlap = request with { Replacement = new(request.Replacement.Window, 1500) };
        if (editor.PreviewRates(owner, [peak, free]) is not { } pending ||
            editor.PreviewRates(owner, [peak, overlap, free]) is not { } mixed ||
            editor.ReviewChanges(owner, pending) is not null)
            throw new ProofFailure("Expected two original drafts before the first publication.");
        sessions.RevokeSession(admin.Session.SessionId);
        if (editor.Publish(admin, denied) is not null || editor.Publish(owner, denied) is not null ||
            editor.Publish(foreign, edit) is not null || publisher.Read(scope) != edit.Before ||
            Rows(journal, scope) is not [] || editor.Publish(owner, edit) != edit.After || editor.Publish(owner, edit) != edit.After ||
            Rows(journal, scope) is not [{ Kind: StandAuditKind.TariffVersionChanged, Sequence: 1 }] ||
            Rows(journal, other) is not [])
            throw new ProofFailure("Unexpected staff publication or audit.");
        if (editor.ReviewChanges(admin, denied) is not null || editor.ReviewChanges(foreign, pending) is not null ||
            editor.ReviewChanges(owner, mixed) is not { Preview: null, Conflicts: [
                { Row: 2, FirstChangedRevision: 2, Original.Amount.MinorUnits: 450, Current.Amount.MinorUnits: 650 }] } review ||
            editor.ResolveChanges(foreign, review, [new(review.Conflicts[0], TariffConflictChoice.KeepPublished)]) is not null ||
            editor.ResolveChanges(admin, review, [new(review.Conflicts[0], TariffConflictChoice.UseRequested)]) is not null ||
            editor.Publish(owner, mixed) is not null || publisher.Read(scope) != edit.After ||
            Rows(journal, scope).Length != 1)
            throw new ProofFailure("Mixed stale draft not isolated from publication.");
        return (edit, editor, owner, journal, pending, review);
    }

    private static StandAuditRow[] Rows(StandAuditJournal journal, TariffScope plan) =>
        JsonSerializer.Deserialize<StandAuditSnapshot>(journal.Capture(plan.TenantId)!.Contents)!.Rows;

    internal async Task<PreparedServicePrice> ExpirePendingAsync(ServiceBooking booking,
        VerifiedVenueCalendarContext context, string key, CancellationToken ct)
    {
        var clock = new Clock(choice.Start.AddHours(-2));
        var testBook = booking.CreateOfferBook(clock, [Terms(context, true).Version]);
        var alternative = await SelectAsync(testBook, context, true, ct);
        var price = await alternative.PrepareAsync(key, ct);
        var observed = false;
        var result = await booking.ConfirmSelectionAsync(context, alternative.Request, key, testBook, price, ct,
            (attempt, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (observed || attempt.Xid.Length == 0)
                    throw new ProofFailure("No pending price confirmation.");
                observed = true;
                clock.Now = deadline;
                return ValueTask.CompletedTask;
            });
        if (!observed || result is not { Phase: ConfirmBookingPhase.PriceChanged, Result.Receipt: null })
            throw new ProofFailure("Expiry at the last price check failed to reject the pending writes.");
        return price;
    }

    internal async Task<PreparedServicePrice> PrepareHistoryAsync(VerifiedVenueCalendarContext context,
        string key, CancellationToken ct)
    {
        if (saved is not [var view] || book is null)
            throw new ProofFailure("No price was displayed.");
        var selected = choice with { Start = view.Start };
        return await book.PreparePriceAsync(context, selected, Terms(context, true), DisplayedClaim, key, ct)
            ?? throw new ProofFailure("Original price missing.");
    }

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

    internal sealed record Selection(ServiceOfferBook Book, VerifiedVenueCalendarContext Context,
        BookingSelectionRequest Request, ServicePriceTerms Terms, ServiceStartView View)
    {
        internal TariffPublication RevisedTariff()
        {
            var rates = Terms.Version.Rates;
            var revised = TariffVersion.Create(Terms.Scope.Tariff, Guid.NewGuid(), "XXX",
                [new(rates[0].Window, 1600), new(rates[1].Window, 1300)]);
            if (revised is null || TariffPublication.Create(Terms.Scope.Tariff, 2, revised) is not { } publication)
                throw new ProofFailure("Invalid replacement rates.");
            return publication;
        }

        internal ServicePriceTerms Receive(TariffPublication publication)
        {
            var scope = Terms.Scope.Tariff;
            var update = TariffPublication.Decode(scope, 2, publication.Active?.Id, publication.Encode());
            if (update is not { Active: { } active } || !Book.TrySynchronize(update) ||
                Book.TrySynchronize(TariffPublication.Create(scope, 1, Terms.Version)!))
                throw new ProofFailure("Failed to load a newer tariff or allowed a rollback.");
            return Terms with { Version = active };
        }

        internal async Task CheckNewPriceAsync(ServicePriceTerms revised, Selection other, CancellationToken ct)
        {
            var page = await Book.SearchAsync(Context, Request, 1, 1, revised, View.ExpiresAt, ct);
            if (page is not [var replacement] || replacement.QuoteId == View.QuoteId ||
                (replacement with { QuoteId = View.QuoteId }) != View ||
                await CheckAsync(ct) is not null ||
                await (this with { Terms = revised }).CheckAsync(ct) is not null ||
                (await (this with { Terms = revised, View = replacement }).CheckAsync(ct))?.Price.BasePrice.VersionId
                    != revised.Version.Id ||
                (await other.CheckAsync(ct))?.Price.Id != other.View.QuoteId)
                throw new ProofFailure("Failed to separate tariff publications with the same total across two clubs.");
        }

        internal async ValueTask<PreparedServicePrice> PrepareAsync(string key, CancellationToken ct) =>
            await Book.PreparePriceAsync(Context, Request, Terms,
                new(View.QuoteId, new(View.Start, View.End), View.Currency, View.MinorUnits), key, ct)
            ?? throw new ProofFailure("Could not prepare displayed price.");

        internal ValueTask<ServicePriceOffer?> CheckAsync(CancellationToken ct) =>
            Book.CheckAsync(Context, Request, Terms,
                new(View.QuoteId, new(View.Start, View.End), View.Currency, View.MinorUnits), ct);
    }

    internal TariffSource CreateSource(VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b,
        int archiveCapacity = 0) => new([Terms(a, true).Version, Terms(b, false).Version], archiveCapacity);

    internal ServiceOfferBook Open(ServiceBooking booking, TariffSource source) =>
        booking.OpenOfferBook(new Clock(choice.Start.AddHours(-2)), source)
            ?? throw new ProofFailure("Incomplete tariff history.");

    internal ServiceOfferBook CreateBook(ServiceBooking booking, VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b)
    {
        var left = Terms(a, true).Version;
        var right = Terms(b, false).Version;
        return booking.LoadOfferBook(new Clock(choice.Start.AddHours(-2)),
            [TariffPublication.Create(left.Scope, 1, left)!, TariffPublication.Create(right.Scope, 1, right)!])
            ?? throw new ProofFailure("Mixed initial tariff scopes.");
    }

    internal ServiceLessonRead WestLesson(ServiceBooking booking, TariffSource source, VerifiedVenueCalendarContext b)
    {
        var clock = new Clock(choice.Start.AddHours(-2));
        var shared = booking.OpenOfferBook(clock, source) ?? throw new ProofFailure("No West lesson book.");
        var plan = new ServiceLessonRead.Plan("Запад", "UTC", 1, new(choice, 1, 1, [30]), Terms(b, false));
        return new(shared, clock, actor => actor == b ? plan : null);
    }

    internal async Task<Selection> SelectAsync(ServiceOfferBook shared, VerifiedVenueCalendarContext context,
        bool split, CancellationToken ct)
    {
        var terms = Terms(context, split);
        var page = await shared.SearchAsync(context, choice, 1, 1, terms, deadline, ct);
        if (page is not [var view] || view.MinorUnits != (split ? 1100 : 1800))
            throw new ProofFailure("Expected a single free afternoon with a price.");
        return new(shared, context, choice with { Start = view.Start }, terms, view);
    }

    private static QuoteClaim Claim(ServicePriceOffer offer) =>
        new(offer.Price.Id, offer.Price.Window, offer.Price.Currency, offer.Price.MinorUnits);

    private ServicePriceTerms Terms(VerifiedVenueCalendarContext context, bool split)
    {
        var session = context.Session.Scope;
        var scope = new TariffScope(session.TenantId, choice.Venue, planId);
        var start = choice.Start;
        var edge = start.AddMinutes(25);
        var end = start.AddMinutes(45);
        // No rates exist for either preparation interval. Charging them would make both offers unavailable.
        // West keeps its displayed 1800 in both plans. Only the afternoon
        // includes a server-approved fixed deduction (1950 - 150).
        var discounted = !split && planId == Afternoon;
        HourlyRate[] rates = split
            ? [new(new(start, edge), 1200), new(new(edge, end), 1800)]
            : [new(new(start, end), discounted ? 2600 : 2400)];
        var tariff = TariffVersion.Create(scope, Initial, "XXX", rates)
            ?? throw new ProofFailure("Invalid fixture tariff.");
        return new(new(scope, session.AccountId), choice.Service, choice.Court, choice.Coach, tariff,
            discounted ? new ApprovedQuoteDiscount("XXX", 150) : null);
    }
}
