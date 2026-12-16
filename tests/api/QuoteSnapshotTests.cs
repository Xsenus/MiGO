using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class QuoteSnapshotTests
{
    private static readonly TariffScope Plan = new(Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000001"), Guid.Parse("30000000-0000-0000-0000-000000000001"));
    private static readonly QuoteScope A = new(Plan, Guid.Parse("40000000-0000-0000-0000-000000000001"));
    private static readonly QuoteScope B = A with
    {
        Tariff = Plan with { TenantId = Guid.Parse("10000000-0000-0000-0000-000000000002") }
    };
    private static readonly Guid Version1 = Guid.Parse("50000000-0000-0000-0000-000000000001");
    private static readonly Guid Version2 = Guid.Parse("50000000-0000-0000-0000-000000000002");
    private static readonly Guid Quote1 = Guid.Parse("60000000-0000-0000-0000-000000000001");
    private static readonly Guid Quote2 = Guid.Parse("60000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Day = new(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Issued = Day.AddHours(10);
    private static readonly DateTimeOffset Expiry = Day.AddHours(10).AddMinutes(3).AddSeconds(17);
    private static readonly ScheduleWindow Slot = new(Day.AddHours(16.5), Day.AddHours(17.5));

    [Fact]
    public void ExactQuoteIsCheckedAgainstTrustedSnapshotWithoutRepricing()
    {
        var snapshot = IssuedQuote();
        Assert.Equal(150_000L, snapshot.MinorUnits);
        Assert.Equal(150_000L, snapshot.BasePrice.MinorUnits);
        Assert.Equal(Version1, snapshot.BasePrice.VersionId);
        Assert.Equal("TST", snapshot.Currency);
        Assert.Null(snapshot.Discount);
        Assert.Equal(Slot, snapshot.Window);

        var result = QuoteSnapshot.CheckClaim(A, snapshot, Claim(snapshot), Issued.AddSeconds(1));
        Assert.Equal(QuoteCheckStatus.Accepted, result.Status);
        Assert.Same(snapshot, result.Snapshot);
    }

    [Fact]
    public void NewTariffAndNewOfferCannotRewriteOrAcceptConsentForAnOldAmount()
    {
        var mutable = new List<HourlyRate> { new(Slot, 150_000) };
        var first = TariffVersion.Create(Plan, Version1, "TST", mutable);
        var original = Get(QuoteSnapshot.Issue(A, Quote1, first, Slot, Issued, Expiry));
        mutable[0] = new(Slot, 200_000);
        var second = TariffVersion.Create(Plan, Version2, "TST", mutable);
        var refreshed = Get(QuoteSnapshot.Issue(A, Quote2, second, Slot, Issued, Expiry));

        Assert.Equal(150_000L, original.MinorUnits);
        Assert.Equal(Version1, original.BasePrice.VersionId);
        Assert.Equal(150_000L, Assert.Single(original.BasePrice.Slices).MinorUnitsPerHour);
        Assert.Equal(200_000L, refreshed.MinorUnits);
        Assert.Equal(Version2, refreshed.BasePrice.VersionId);
        Assert.Same(original, QuoteSnapshot.CheckClaim(A, original, Claim(original), Issued).Snapshot);
        Reject(A, original, Claim(refreshed), Issued, QuoteCheckStatus.Unavailable);
        Reject(A, refreshed, Claim(original) with { QuoteId = refreshed.Id }, Issued, QuoteCheckStatus.DifferentOffer);
        var slices = Assert.IsAssignableFrom<IList<HourlyRate>>(original.BasePrice.Slices);
        Assert.Throws<NotSupportedException>(() => slices[0] = new(Slot, 1));
    }

    [Fact]
    public void IssueAndExpiryAreExplicitInclusiveAndExclusiveThresholds()
    {
        var snapshot = Get(QuoteSnapshot.Issue(A, Quote1, Version(A.Tariff), Slot,
            Issued.ToOffset(TimeSpan.FromHours(5.5)), Expiry.ToOffset(TimeSpan.FromHours(-3))));
        var claim = Claim(snapshot) with
        {
            Window = new(Slot.Start.ToOffset(TimeSpan.FromHours(4)), Slot.End.ToOffset(TimeSpan.FromHours(-5)))
        };

        Assert.Equal(Issued, snapshot.IssuedAt);
        Assert.Equal(Expiry, snapshot.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, snapshot.IssuedAt.Offset);
        Assert.Equal(TimeSpan.Zero, snapshot.ExpiresAt.Offset);
        Reject(A, snapshot, claim, Issued.AddTicks(-1), QuoteCheckStatus.NotYetValid);
        Assert.Same(snapshot, QuoteSnapshot.CheckClaim(A, snapshot, claim, Issued).Snapshot);
        Assert.Same(snapshot, QuoteSnapshot.CheckClaim(A, snapshot, claim, Expiry.AddTicks(-1)).Snapshot);
        Reject(A, snapshot, claim, Expiry, QuoteCheckStatus.Expired);
        Reject(A, snapshot, claim, Expiry.AddTicks(1), QuoteCheckStatus.Expired);
        Reject(A, snapshot, claim with { MinorUnits = 1 }, Expiry, QuoteCheckStatus.Expired);
    }

    [Fact]
    public void NeverTrustsAClaimedAmountCurrencyOrDifferentWindow()
    {
        var snapshot = IssuedQuote();
        var valid = Claim(snapshot);
        foreach (var changed in new[]
        {
            valid with { MinorUnits = 1_500 }, // Не считаем 1 500 старших единиц 150 000 младшими автоматически.
            valid with { MinorUnits = 150_001 }, valid with { MinorUnits = -1 },
            valid with { Currency = "RUB" }, valid with { Currency = "tst" }, valid with { Currency = null },
            valid with { Window = Slot with { End = Slot.End.AddTicks(1) } },
        })
        {
            Reject(A, snapshot, changed, Issued, QuoteCheckStatus.DifferentOffer);
        }
        Assert.Equal(150_000L, snapshot.MinorUnits);
    }

    [Fact]
    public void CapturesOnlyExplicitDeductionInMinorUnitsWithoutRoundingAgain()
    {
        var five = RateVersion(Plan, Version1, new HourlyRate(Slot, 5));
        var deduction = new ApprovedQuoteDiscount("TST", 1); // Математическая фикстура, не предложенная скидка.
        var adjusted = Get(QuoteSnapshot.Issue(A, Quote1, five, Slot, Issued, Expiry, deduction));
        Assert.Equal(deduction, adjusted.Discount);
        Assert.Equal(5L, adjusted.BasePrice.MinorUnits);
        Assert.Equal(4L, adjusted.MinorUnits);
        Assert.Same(adjusted, QuoteSnapshot.CheckClaim(A, adjusted, Claim(adjusted), Issued).Snapshot);
        Reject(A, adjusted, Claim(adjusted) with { MinorUnits = 5 }, Issued, QuoteCheckStatus.DifferentOffer);

        var full = Get(QuoteSnapshot.Issue(A, Quote2, five, Slot, Issued, Expiry, new("TST", 5)));
        Assert.Equal(0L, full.MinorUnits);
        foreach (var invalid in new ApprovedQuoteDiscount[] { new("TST", -1), new("TST", 6), new("RUB", 1) })
        {
            Assert.Equal(new(QuoteIssueStatus.InvalidDiscount),
                QuoteSnapshot.Issue(A, Quote1, five, Slot, Issued, Expiry, invalid));
        }
    }

    [Fact]
    public void PreservesPriorHalfUpRoundingAndRefusesIncompleteCoverage()
    {
        var halfHour = new ScheduleWindow(Slot.Start, Slot.Start.AddMinutes(30));
        var tiny = RateVersion(Plan, Version1, new HourlyRate(halfHour, 1));
        var quote = Get(QuoteSnapshot.Issue(A, Quote1, tiny, halfHour, Issued, Expiry));

        Assert.Equal(1L, quote.BasePrice.MinorUnits);
        Assert.Equal(1L, quote.MinorUnits);
        Assert.Equal(new(QuoteIssueStatus.PriceUnavailable), QuoteSnapshot.Issue(A, Quote2, tiny, Slot, Issued, Expiry));
    }

    [Fact]
    public void RequiresServerIdValidWindowAndExplicitFutureExpiry()
    {
        var version = Version(Plan);
        foreach (var invalid in new[]
        {
            QuoteSnapshot.Issue(A, Guid.Empty, version, Slot, Issued, Expiry),
            QuoteSnapshot.Issue(A, Quote1, version, Slot with { End = Slot.Start }, Issued, Expiry),
            QuoteSnapshot.Issue(A, Quote1, version, Slot, Issued, Issued),
            QuoteSnapshot.Issue(A, Quote1, version, Slot, Issued, Issued.AddTicks(-1)),
        })
        {
            Assert.Equal(new(QuoteIssueStatus.InvalidTerms), invalid);
        }
    }

    [Fact]
    public void MissingOrDefaultServerInstantsNeverIssueOrAcceptAnOffer()
    {
        var version = Version(Plan);
        var zeroWithOffset = DateTimeOffset.MinValue.ToOffset(TimeSpan.FromHours(1));
        DateTimeOffset?[] missing = [null, default(DateTimeOffset), zeroWithOffset];
        foreach (var missingInstant in missing)
        {
            Assert.Equal(new(QuoteIssueStatus.InvalidTerms),
                QuoteSnapshot.Issue(A, Quote1, version, Slot, missingInstant, Expiry));
            Assert.Equal(new(QuoteIssueStatus.InvalidTerms),
                QuoteSnapshot.Issue(A, Quote1, version, Slot, Issued, missingInstant));
        }

        var snapshot = IssuedQuote();
        var claim = Claim(snapshot);
        foreach (var missingInstant in missing)
        {
            Reject(A, snapshot, claim, missingInstant, QuoteCheckStatus.TimeUnavailable);
            Reject(A, snapshot, claim with { MinorUnits = 1 }, missingInstant, QuoteCheckStatus.TimeUnavailable);
            Reject(B, snapshot, claim, missingInstant, QuoteCheckStatus.Unavailable);
        }
    }

    [Fact]
    public void TenantVenuePlanSubjectAndQuoteIdentityMustAllMatch()
    {
        var quotedA = IssuedQuote();
        var quotedB = Get(QuoteSnapshot.Issue(B, Quote1, Version(B.Tariff), Slot, Issued, Expiry));
        Assert.Same(quotedB, QuoteSnapshot.CheckClaim(B, quotedB, Claim(quotedB), Issued).Snapshot);
        Assert.Equal(new(QuoteIssueStatus.Unavailable), QuoteSnapshot.Issue(B, Quote1, Version(Plan), Slot, Issued, Expiry));
        foreach (var other in new QuoteScope?[]
        {
            null, B, A with { SubjectId = Guid.Empty }, A with { SubjectId = Version2 },
            A with { Tariff = Plan with { VenueId = Version2 } }, A with { Tariff = Plan with { PlanId = Version2 } }
        })
        {
            Reject(other, quotedA, Claim(quotedA), Issued, QuoteCheckStatus.Unavailable);
        }

        Reject(A, quotedA, Claim(quotedA) with { QuoteId = Quote2 }, Issued, QuoteCheckStatus.Unavailable);
        Reject(A, null, Claim(quotedA), Issued, QuoteCheckStatus.Unavailable);
    }

    private static TariffVersion Version(TariffScope scope) => RateVersion(scope, Version1,
        new(new(Day.AddHours(16), Day.AddHours(17)), 120_000), new(new(Day.AddHours(17), Day.AddHours(18)), 180_000));
    private static TariffVersion RateVersion(TariffScope scope, Guid id, params HourlyRate[] rates) =>
        Assert.IsType<TariffVersion>(TariffVersion.Create(scope, id, "TST", rates));

    private static QuoteSnapshot IssuedQuote() => Get(QuoteSnapshot.Issue(A, Quote1, Version(Plan), Slot, Issued, Expiry));

    private static QuoteSnapshot Get(QuoteIssue issue)
    {
        Assert.Equal(QuoteIssueStatus.Issued, issue.Status);
        return Assert.IsType<QuoteSnapshot>(issue.Snapshot);
    }

    private static QuoteClaim Claim(QuoteSnapshot snapshot) =>
        new(snapshot.Id, snapshot.Window, snapshot.Currency, snapshot.MinorUnits);

    private static void Reject(QuoteScope? scope, QuoteSnapshot? quote, QuoteClaim claim,
        DateTimeOffset? at, QuoteCheckStatus expected)
    {
        var result = QuoteSnapshot.CheckClaim(scope, quote, claim, at);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Snapshot);
    }
}
