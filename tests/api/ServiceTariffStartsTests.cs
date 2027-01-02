using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private sealed record StartDesk(ServicePriceTerms Terms, VenueTariffAccess Policy, TariffOperator Owner,
        VenueTariffEditor Editor, TariffSource Publisher, StandIdentityBoundary Sessions, StandAuditJournal Audit)
    {
        internal VenueTariffEditor.Draft Prepare(DateTimeOffset from, long rate = 0)
        {
            var head = Publisher.Read(Policy.Scope)!;
            var start = TimeZoneInfo.ConvertTime(from, Policy.Zone);
            var end = TimeZoneInfo.ConvertTime(from.AddMinutes(30), Policy.Zone);
            return Assert.IsType<VenueTariffEditor.Draft>(Editor.Preview(Owner, new(Policy.Scope, head.Revision,
                head.Active!.Id, head.Active.Currency, new(new(start, end), rate))));
        }
    }

    private StartDesk OpenStarts(ServicePriceTerms terms)
    {
        var scope = terms.Scope.Tariff;
        var publisher = new TariffSource([terms.Version], archiveCapacity: 4);
        var sessions = new StandIdentityBoundary(clock, [new(Context.Session, clock.Now.AddHours(-2), clock.Now.AddDays(2))],
            [Context.Session.Scope], []);
        var audit = new StandAuditJournal([Tenant], clock, 4, 4096);
        var editor = new VenueTariffEditor(scope, publisher, sessions, audit);
        var owner = new TariffOperator(Context.Session, new(Tenant, RoleScopeKind.Venue, Venue), StandRole.ClubOwner);
        var policy = new VenueTariffAccess(scope, 1, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"), true,
            [new(new(Tenant, RoleScopeKind.Tenant), Account, owner.Role, true, StandPermit.ChangeTariff)],
            SameDay: true);
        Assert.True(editor.TryRefresh(policy));
        return new(terms, policy, owner, editor, publisher, sessions, audit);
    }

    private ValueTask<ServiceTariffStarts?> CompareStarts(StartDesk desk, VenueTariffEditor.Draft draft,
        CancellationToken ct = default) =>
        new ServiceTariffStarts.Reader(calendar, source).ReadAsync(Context, First, 3, 30, desk.Terms,
            desk.Editor, desk.Owner, draft, ct);

    [Fact]
    public async Task FreeStartsCompareBaseRatesOnceWithoutDiscountOrPreparationAndKeepLiveOffers()
    {
        var desk = OpenStarts(Terms());
        var draft = desk.Prepare(Start.AddMinutes(30));
        var book = Book(desk.Terms);
        var offer = (await book.SearchAsync(Context, First, 3, 30, desk.Terms, Deadline, default))![0];
        Assert.Equal(1400, offer.MinorUnits);
        var audit = desk.Audit.Capture(Tenant)!.Contents;
        var rates = desk.Publisher.Capture(desk.Policy.Scope)!.Contents;
        var result = await CompareStarts(desk, draft);
        Assert.NotNull(result);
        Assert.Equal(1, result.CurrentRevision);
        Assert.Equal("XXX", result.Currency);
        Assert.Equal(new[] { Start, Start.AddHours(1) }, result.Rows.Select(r => r.Slot.Start));
        Assert.Equal(new long[] { 1500, 1800 }, result.Rows.Select(r => r.Current.Amount!.MinorUnits));
        Assert.Equal(new long[] { 600, 1800 }, result.Rows.Select(r => r.Proposed.Amount!.MinorUnits));
        Assert.Equal(new long[] { 1200, 0 }, result.Rows[0].Proposed.Amount!.Slices.Select(s => s.MinorUnitsPerHour));
        Assert.Equal(2, source.Searches); // One customer search and one staff page.
        Assert.Equal(0, source.Checks);
        Assert.Equal(audit, desk.Audit.Capture(Tenant)!.Contents);
        Assert.Equal(rates, desk.Publisher.Capture(desk.Policy.Scope)!.Contents);
        Assert.NotNull(await book.CheckAsync(Context, First with { Start = offer.Start }, desk.Terms, Claim(offer), default));
        Assert.Same(draft.After, desk.Editor.Publish(desk.Owner, draft));
        Assert.Null(await CompareStarts(desk, draft));
        Assert.Equal(2, source.Searches);
    }

    [Fact]
    public async Task AGapHasAnExplicitReasonAndNoAmountWhileNoEligibleGamesIsAnEmptyComparison()
    {
        var desk = OpenStarts(Terms(minutes: 119));
        var draft = desk.Prepare(Start);
        var page = await CompareStarts(desk, draft);
        Assert.NotNull(page);
        Assert.Equal(900, page.Rows[0].Proposed.Amount!.MinorUnits);
        Assert.Equal(new TariffResult(TariffStatus.MissingRate), page.Rows[1].Current);
        Assert.Equal(new TariffResult(TariffStatus.MissingRate), page.Rows[1].Proposed);
        source.Indices = [];
        Assert.Empty((await CompareStarts(desk, draft))!.Rows);
        source.Indices = [2, 0];
        Assert.Null(await CompareStarts(desk, draft));
        source.Indices = [0, 0];
        Assert.Null(await CompareStarts(desk, draft));
        source.Indices = [0, 2];
        source.RepeatedHour = true; // +02 is impossible in Berlin in January.
        Assert.Null(await CompareStarts(desk, draft));
    }

    [Fact]
    public async Task WrongClubSessionRoleResourceOrPlanDefinitionCannotEvenReadThePage()
    {
        var desk = OpenStarts(Terms());
        var draft = desk.Prepare(Start);
        var changed = TariffVersion.Create(desk.Policy.Scope, desk.Terms.Version.Id, "XXX",
            [.. desk.Terms.Version.Rates, new(new(Start.AddDays(1), Start.AddDays(2)), 0)])!;
        var foreign = Context.Session with { Scope = new(Guid.NewGuid(), Account) };
        var other = Context.Session with { SessionId = Guid.NewGuid() };
        var reader = new ServiceTariffStarts.Reader(calendar, source);
        foreach (var actor in new[] { foreign, other })
        {
            Assert.Null(await reader.ReadAsync(Context with { Session = actor }, First, 3, 30, desk.Terms,
                desk.Editor, desk.Owner, draft, default));
            Assert.Null(await reader.ReadAsync(Context, First, 3, 30, desk.Terms,
                desk.Editor, desk.Owner with { Session = actor }, draft, default));
        }
        foreach (var terms in new[] { null, Terms(), Terms(tenant: Guid.NewGuid()), desk.Terms with { Version = changed },
                     desk.Terms with { Court = Guid.NewGuid() }, desk.Terms with { Coach = Guid.NewGuid() },
                     desk.Terms with { Scope = desk.Terms.Scope with { SubjectId = Guid.NewGuid() } } })
            Assert.Null(await reader.ReadAsync(Context, First, 3, 30, terms, desk.Editor, desk.Owner, draft, default));
        Assert.Null(await reader.ReadAsync(Context, First, 3, 30, desk.Terms, desk.Editor,
            desk.Owner with { Role = StandRole.VenueAdmin }, draft, default));
        Assert.Null(await reader.ReadAsync(Context, First, 97, 1, desk.Terms, desk.Editor, desk.Owner, draft, default));
        Assert.Equal(0, source.Searches);
    }

    [Theory]
    [InlineData("service")]
    [InlineData("rival")]
    [InlineData("withdrawn")]
    [InlineData("settings")]
    [InlineData("starts now")]
    [InlineData("expired draft")]
    public async Task ChangesDuringAvailabilityDiscardEvenAnEmptyComparison(string change)
    {
        var desk = OpenStarts(Terms());
        var draft = desk.Prepare(Start.AddMinutes(30));
        var rival = desk.Prepare(Start, 2700);
        source.Indices = [];
        source.Wait = () =>
        {
            switch (change)
            {
                case "service":
                    Assert.Equal(ServiceReload.Applied, calendar.TryReload(Manifest.Replace("Revision\":1", "Revision\":2")));
                    break;
                case "rival": Assert.Same(rival.After, desk.Editor.Publish(desk.Owner, rival)); break;
                case "withdrawn": desk.Sessions.RevokeSession(Context.Session.SessionId); break;
                case "settings": Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 2 })); break;
                case "starts now": clock.Now = Start; break;
                case "expired draft": clock.Now = Start.AddMinutes(30); break;
            }
        };
        Assert.Null(await CompareStarts(desk, draft));
        Assert.Equal(1, source.Searches);
        if (change == "starts now")
            Assert.NotNull(desk.Editor.InspectDraft(desk.Owner, draft));
    }

    private sealed class DelayedStarts(Source inner) : IServiceStartReader
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext context, ServiceStarts page,
            CancellationToken ct)
        {
            var slots = await inner.ReadStartsAsync(context, page, ct);
            await Release.Task.WaitAsync(ct);
            return slots;
        }
    }

    [Fact]
    public async Task CanPublishDuringTheWaitThenRetryWithNewTermsAndARevisedDraft()
    {
        var desk = OpenStarts(Terms());
        var draft = desk.Prepare(Start);
        var rival = desk.Prepare(Start.AddHours(1), 2400);
        var delayed = new DelayedStarts(source);
        var waiting = new ServiceTariffStarts.Reader(calendar, delayed).ReadAsync(Context, First, 3, 30, desk.Terms,
            desk.Editor, desk.Owner, draft, default).AsTask();
        try
        {
            Assert.False(waiting.IsCompleted);
            Assert.Equal(1, source.Searches);
            Assert.Same(rival.After, await Task.Run(() => desk.Editor.Publish(desk.Owner, rival)));
        }
        finally { delayed.Release.SetResult(); }
        Assert.Null(await waiting);
        Assert.Null(desk.Editor.Publish(desk.Owner, draft));
        var revised = desk.Prepare(Start);
        Assert.Null(await CompareStarts(desk, revised));
        var updated = desk with { Terms = desk.Terms with { Version = rival.After.Active! } };
        var retry = await CompareStarts(updated, revised);
        Assert.NotNull(retry);
        Assert.Equal(2, retry.CurrentRevision);
        Assert.Equal(new long[] { 1500, 2100 }, retry.Rows.Select(r => r.Current.Amount!.MinorUnits));
        Assert.Equal(new long[] { 900, 2100 }, retry.Rows.Select(r => r.Proposed.Amount!.MinorUnits));
        Assert.Equal(2, source.Searches);
    }

    [Fact]
    public async Task CancellationAfterReadingDoesNotConsumeTheDraft()
    {
        var desk = OpenStarts(Terms());
        var draft = desk.Prepare(Start);
        using var cancel = new CancellationTokenSource();
        source.Wait = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompareStarts(desk, draft, cancel.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompareStarts(desk, draft, cancel.Token).AsTask());
        Assert.Equal(1, source.Searches);
        source.Wait = null;
        Assert.NotNull(await CompareStarts(desk, draft));
    }

    [Fact]
    public async Task EarlierWallClockAtTheEndOfPlayStillRepresentsThirtyBillableMinutes()
    {
        var instant = new DateTimeOffset(2044, 10, 30, 0, 30, 0, TimeSpan.Zero);
        clock.Now = instant.AddHours(-2);
        source.RepeatedHour = true;
        var terms = Terms();
        var desk = OpenStarts(terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(instant, instant.AddHours(2)), 1200)])!, Discount = null });
        var repeated = instant.AddMinutes(30).ToOffset(TimeSpan.FromHours(1));
        var draft = desk.Editor.Preview(desk.Owner, new(desk.Policy.Scope, 1, desk.Terms.Version.Id, "XXX",
            new(new(repeated, repeated.AddHours(1)), 1800)));
        Assert.NotNull(draft);
        var shorter = BookingServiceTimes.Parse(Manifest.Replace("[60]", "[30]"))!;
        var page = await new ServiceTariffStarts.Reader(shorter, source).ReadAsync(Context,
            First with { Start = instant, Minutes = 30 }, 3, 30, desk.Terms, desk.Editor, desk.Owner, draft, default);
        Assert.NotNull(page);
        Assert.True(page.Rows[0].Slot.Start.EqualsExact(instant.ToOffset(TimeSpan.FromHours(2))));
        Assert.True(page.Rows[0].Slot.End.EqualsExact(repeated));
        Assert.True(page.Rows[1].Slot.Start.EqualsExact(repeated.AddMinutes(30)));
        Assert.True(page.Rows[1].Slot.End.EqualsExact(repeated.AddHours(1)));
        Assert.Equal(new long[] { 600, 600 }, page.Rows.Select(r => r.Current.Amount!.MinorUnits));
        Assert.Equal(new long[] { 600, 900 }, page.Rows.Select(r => r.Proposed.Amount!.MinorUnits));
    }

    [Fact]
    public async Task BerlinRepeatedHourChargesOnlyTheSelectedOccurrenceAtTheNewRate()
    {
        var instant = new DateTimeOffset(2044, 10, 30, 0, 30, 0, TimeSpan.Zero);
        clock.Now = instant.AddHours(-2);
        source.RepeatedHour = true;
        var terms = Terms();
        var desk = OpenStarts(terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(instant, instant.AddHours(2)), 1800)])! });
        var draft = desk.Prepare(instant.AddHours(1), 2400);
        var result = await new ServiceTariffStarts.Reader(calendar, source).ReadAsync(Context,
            First with { Start = instant }, 3, 30, desk.Terms, desk.Editor, desk.Owner, draft, default);
        Assert.NotNull(result);
        var early = result.Rows[0];
        var late = result.Rows[1];
        Assert.Equal(early.Slot.Start.DateTime, late.Slot.Start.DateTime);
        Assert.Equal(TimeSpan.FromHours(2), early.Slot.Start.Offset);
        Assert.True(early.Slot.End.EqualsExact(late.Slot.Start));
        Assert.Equal(TimeSpan.FromHours(1), late.Slot.Start.Offset);
        Assert.Equal(new long[] { 1800, 1800 }, result.Rows.Select(r => r.Current.Amount!.MinorUnits));
        Assert.Equal(new long[] { 1800, 2100 }, result.Rows.Select(r => r.Proposed.Amount!.MinorUnits));
    }
}
