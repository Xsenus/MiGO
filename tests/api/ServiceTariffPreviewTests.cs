using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private sealed record DraftDesk(TariffSource Rates, VenueTariffEditor Editor, TariffOperator Owner,
        VenueTariffAccess Policy, StandIdentityBoundary Sessions, StandAuditJournal Audit,
        SubmittedServiceChoice Choice, TabReader Reader)
    {
        internal VenueTariffEditor.Draft Prepare(long rate = 2100)
        {
            var head = Rates.Read(Policy.Scope)!;
            var start = Choice.Displayed.Window.Start;
            return Assert.IsType<VenueTariffEditor.Draft>(Editor.Preview(Owner, new(Policy.Scope, head.Revision,
                head.Active!.Id, head.Active.Currency, new(new(start, start.AddMinutes(30)), rate))));
        }

        internal ValueTask<ServiceTariffPreview?> Preview(VenueTariffEditor.Draft draft, CancellationToken ct = default) =>
            ServiceTariffPreview.ReadAsync(Reader, Context, Choice, Editor, Owner, draft, ct);
    }

    private async Task<DraftDesk> OpenDraftDeskAsync(string variant = "")
    {
        var (_, claim, price) = await StoredAsync();
        var scope = new TariffScope(Tenant, Venue, variant == "plan" ? Guid.NewGuid() : price.PlanId);
        var version = TariffVersion.Create(scope, variant == "version" ? Guid.NewGuid() : price.TariffVersionId,
            price.Currency, variant == "slices" ? [new(claim.Window, 1500)] : price.Slices)!;
        var rates = new TariffSource([version], variant == "no journal" ? 0 : 6);
        var staff = new TariffOperator(Context.Session, new(Tenant, RoleScopeKind.Venue, Venue), StandRole.ClubOwner);
        var sessions = new StandIdentityBoundary(clock, [new(Context.Session, Start.AddHours(-2), Start.AddHours(1))],
            [Context.Session.Scope], []);
        var audit = new StandAuditJournal([Tenant], clock, 4, 4096);
        var policy = new VenueTariffAccess(scope, 1, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"), true,
            [new(new(Tenant, RoleScopeKind.Tenant), Account, StandRole.ClubOwner, true, StandPermit.ChangeTariff)],
            SameDay: true);
        var editor = new VenueTariffEditor(scope, rates, sessions, audit);
        Assert.True(editor.TryRefresh(policy));
        var request = new SubmittedServiceChoice(First with { Start = claim.Window.Start }, PriceKey, claim);
        var confirmed = PricedConfirmationResult.Match(Observed(ConfirmBookingPhase.Reconciled),
            variant == "zone" ? price with { Zone = "UTC" } : price, claim);
        return new(rates, editor, staff, policy, sessions, audit, request,
            new TabReader(request, variant == "no receipt" ? default : confirmed));
    }

    [Fact]
    public async Task StaffCanCompareAnUnpublishedGroupWithTheAgreedPriceAndTheCurrentBaseWithoutWriting()
    {
        var desk = await OpenDraftDeskAsync();
        var first = desk.Prepare();
        var scope = desk.Policy.Scope;
        Assert.Same(first.After, desk.Editor.Publish(desk.Owner, first));
        var journal = desk.Audit.Capture(Tenant)!;
        var original = desk.Rates.Capture(scope)!;
        var start = desk.Choice.Displayed.Window.Start;
        RateChange Change(int from, int to, long rate) => new(scope, 2, first.After.Active!.Id, "XXX",
            new(new(start.AddMinutes(from), start.AddMinutes(to)), rate));
        var draft = desk.Editor.PreviewRates(desk.Owner, [Change(30, 60, 3000), Change(0, 15, 0)]);
        Assert.NotNull(draft);
        clock.Now = Deadline.AddMinutes(1); // The accepted offer has expired, the future edit has not.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var result = await desk.Preview(draft);
            Assert.NotNull(result);
            Assert.Equal(1, result.History.BookedRevision);
            Assert.Equal(1500, result.History.BaseMinorUnits);
            Assert.Equal(100, result.History.DiscountMinorUnits);
            Assert.Equal(1400, result.History.BookedMinorUnits);
            Assert.Equal(2, result.CurrentRevision);
            Assert.Equal(1950, result.Current.Amount!.MinorUnits);
            Assert.Equal(2025, result.Proposed.Amount!.MinorUnits);
            Assert.Equal(new long[] { 0, 2100, 3000 }, result.Proposed.Amount.Slices.Select(s => s.MinorUnitsPerHour));
            Assert.Equal(journal.Contents, desk.Audit.Capture(Tenant)!.Contents);
            Assert.Equal(original.Contents, desk.Rates.Capture(scope)!.Contents);
        }
        Assert.Same(draft.After, desk.Editor.Publish(desk.Owner, draft));
        Assert.Null(await desk.Preview(draft));
        Assert.Same(draft.After, desk.Editor.Publish(desk.Owner, draft));
        Assert.Equal(2, desk.Reader.Calls);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("version")]
    [InlineData("slices")]
    [InlineData("zone")]
    [InlineData("no receipt")]
    [InlineData("no journal")]
    public async Task NeitherAnEditingGrantNorEqualAmountsEstablishTheOriginalPlan(string variant)
    {
        var desk = await OpenDraftDeskAsync(variant);
        var draft = desk.Prepare();
        Assert.Null(await desk.Preview(draft));
        Assert.Equal(variant == "no journal" ? 0 : 1, desk.Reader.Calls);
        Assert.Same(draft.Before, desk.Rates.Read(desk.Policy.Scope));
    }

    [Fact]
    public async Task WrongClubSessionVenueRoleOrInvalidSelectionNeverStartsReceiptLookup()
    {
        var desk = await OpenDraftDeskAsync();
        var draft = desk.Prepare();
        var sibling = Context.Session with { SessionId = Guid.NewGuid() };
        var other = Context.Session with { Scope = new(Guid.NewGuid(), Account) };
        foreach (var actor in new[] { sibling, other })
        {
            Assert.Null(await ServiceTariffPreview.ReadAsync(desk.Reader, Context with { Session = actor },
                desk.Choice, desk.Editor, desk.Owner, draft, default));
            Assert.Null(await ServiceTariffPreview.ReadAsync(desk.Reader, Context with { Session = actor },
                desk.Choice, desk.Editor, desk.Owner with { Session = actor }, draft, default));
        }
        foreach (var staff in new[] { desk.Owner with { Role = StandRole.VenueAdmin },
                     desk.Owner with { SelectedVenue = default } })
            Assert.Null(await ServiceTariffPreview.ReadAsync(desk.Reader, Context, desk.Choice,
                desk.Editor, staff, draft, default));
        foreach (var request in new[] { desk.Choice with { Key = "" },
                     desk.Choice with { Selection = First with { Venue = Guid.NewGuid(), Start = desk.Choice.Selection.Start } } })
            Assert.Null(await ServiceTariffPreview.ReadAsync(desk.Reader, Context, request, desk.Editor,
                desk.Owner, draft, default));
        Assert.Equal(0, desk.Reader.Calls);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("membership")]
    [InlineData("settings")]
    [InlineData("start")]
    [InlineData("other draft")]
    [InlineData("published")]
    [InlineData("pause")]
    public async Task LosingTheDraftDuringReceiptReadSuppressesTheWholePreview(string change)
    {
        var desk = await OpenDraftDeskAsync();
        var draft = desk.Prepare();
        var rival = desk.Prepare(2700);
        desk.Reader.Wait = () =>
        {
            switch (change)
            {
                case "revoked": desk.Sessions.RevokeSession(Context.Session.SessionId); break;
                case "membership": desk.Sessions.RevokeMembership(Context.Session.Scope); break;
                case "settings":
                    Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 2, Editors = [] }));
                    Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 3 }));
                    break;
                case "start": clock.Now = Start; break;
                case "other draft": Assert.Same(rival.After, desk.Editor.Publish(desk.Owner, rival)); break;
                case "published": Assert.Same(draft.After, desk.Editor.Publish(desk.Owner, draft)); break;
                case "pause": Assert.True(desk.Rates.TryPublish(desk.Policy.Scope, 1, null)); break;
            }
        };
        Assert.Null(await desk.Preview(draft));
        Assert.Null(await desk.Preview(draft));
        Assert.Equal(1, desk.Reader.Calls);
    }

    [Fact]
    public async Task CancelledComparisonDoesNotConsumeTheDraft()
    {
        var desk = await OpenDraftDeskAsync();
        var draft = desk.Prepare();
        using var cancel = new CancellationTokenSource();
        desk.Reader.Wait = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desk.Preview(draft, cancel.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desk.Preview(draft, cancel.Token).AsTask());
        Assert.Equal(1, desk.Reader.Calls);
        desk.Reader.Wait = null;
        Assert.NotNull(await desk.Preview(draft));
    }
}
