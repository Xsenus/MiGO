using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class TariffCalculatorTests
{
    private static readonly TariffScope A = new(Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000001"), Guid.Parse("30000000-0000-0000-0000-000000000001"));
    private static readonly TariffScope B = A with { TenantId = Guid.Parse("10000000-0000-0000-0000-000000000002") };
    private static readonly Guid V1 = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid V2 = Guid.Parse("40000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Day = new(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AcceptedStandExampleClipsAndSplitsAtSeventeen()
    {
        // Только в этой фикстуре 1 условная единица = 100 младших; расчёт не знает коэффициента отображения.
        var v = Version(A, V1, Rate(17 * 60, 21 * 60, 180_000), Rate(12 * 60, 17 * 60, 120_000));
        var quote = Amount(v, Window(16 * 60 + 30, 17 * 60 + 30), A);

        Assert.Equal(150_000L, quote.MinorUnits);
        Assert.Equal("TST", quote.Currency);
        Assert.Equal(V1, quote.VersionId);
        Assert.Equal([Rate(16 * 60 + 30, 17 * 60, 120_000), Rate(17 * 60, 17 * 60 + 30, 180_000)], quote.Slices);
    }

    [Fact]
    public void ExactEndpointAndEquivalentOffsetsUseTheSameHalfOpenSlices()
    {
        var v = Version(A, V1, Rate(60, 120, 120_000), Rate(120, 180, 180_000));
        Assert.Equal(Rate(90, 120, 120_000), Assert.Single(Amount(v, Window(90, 120), A).Slices));
        Assert.Equal(Rate(120, 150, 180_000), Assert.Single(Amount(v, Window(120, 150), A).Slices));

        var request = new ScheduleWindow(Day.AddMinutes(90).ToOffset(TimeSpan.FromHours(5.5)),
            Day.AddMinutes(150).ToOffset(TimeSpan.FromHours(-4)));
        var result = Amount(v, request, A);
        Assert.Equal(150_000L, result.MinorUnits);
        Assert.All(result.Slices, slice => Assert.Equal(TimeSpan.Zero, slice.Window.Start.Offset));
        Assert.All(result.Slices, slice => Assert.Equal(TimeSpan.Zero, slice.Window.End.Offset));
    }

    [Fact]
    public void RoundsExactTotalOnceAndHalfUpWithoutRoundingSlices()
    {
        var split = Version(A, V1, Rate(0, 30, 1), Rate(30, 60, 1));
        Assert.Equal(1L, Amount(split, Window(0, 60), A).MinorUnits); // 0,5 + 0,5: не 2.
        Assert.Equal(1L, Amount(split, Window(0, 30), A).MinorUnits);
        Assert.Equal(0L, Amount(split, Window(0, 29), A).MinorUnits);
        Assert.Equal(1L, Amount(split, Window(0, 31), A).MinorUnits);
        var zero = Version(A, V1, Rate(0, 60, 0));
        Assert.Equal(0L, Amount(zero, Window(0, 60), A).MinorUnits);
    }

    [Fact]
    public void NoOverflowOrLossOfPrecisionNearTheIntegerLimit()
    {
        var v = Version(A, V1, Rate(0, 120, long.MaxValue));
        Assert.Equal(long.MaxValue, Amount(v, Window(0, 60), A).MinorUnits);
        Assert.Equal(4_611_686_018_427_387_904L, Amount(v, Window(0, 30), A).MinorUnits);
        Reject(v, Window(0, 120), A, TariffStatus.AmountOverflow);
    }

    [Fact]
    public void CoverageGapsCannotBecomeFreeOrPartialPrices()
    {
        var v = Version(A, V1, Rate(60, 120, 100), Rate(121, 180, 200));
        Reject(v, Window(59, 90), A, TariffStatus.MissingRate);
        Reject(v, Window(90, 150), A, TariffStatus.MissingRate);
        Reject(v, Window(150, 181), A, TariffStatus.MissingRate);
        Reject(v, Window(240, 300), A, TariffStatus.MissingRate);
        Reject(v, Window(90, 90), A, TariffStatus.InvalidWindow);
        Reject(v, Window(91, 90), A, TariffStatus.InvalidWindow);
    }

    [Fact]
    public void RejectsAmbiguousOrMalformedVersionWithoutInventingPriority()
    {
        Assert.Null(TariffVersion.Create(A, V1, "TST", [Rate(0, 60, 100), Rate(59, 120, 200)]));
        Assert.Null(TariffVersion.Create(A, V1, "TST", [Rate(0, 60, 100), Rate(0, 60, 200)]));
        Assert.Null(TariffVersion.Create(A, V1, "TST", [Rate(60, 60, 100)]));
        Assert.Null(TariffVersion.Create(A, V1, "TST", [Rate(60, 61, -1)]));
        Assert.Null(TariffVersion.Create(A, V1, "TST", []));
        Assert.Null(TariffVersion.Create(A, V1, "rUb", [Rate(0, 60, 100)]));
        Assert.Null(TariffVersion.Create(A, Guid.Empty, "TST", [Rate(0, 60, 100)]));
        Assert.Null(TariffVersion.Create(default, V1, "TST", [Rate(0, 60, 100)]));

        var distinct = Enumerable.Range(0, 257).Select(i => Rate(i, i + 1, 100)).ToArray();
        Assert.NotNull(TariffVersion.Create(A, V1, "TST", distinct[..256]));
        Assert.Null(TariffVersion.Create(A, V1, "TST", distinct));
    }

    [Fact]
    public void RepricingUsesOnlyExplicitlySelectedVersionWithoutChangingPriorCalculation()
    {
        var mutable = new List<HourlyRate> { Rate(0, 60, 100) };
        var first = TariffVersion.Create(A, V1, "TST", mutable)!;
        var before = Amount(first, Window(0, 60), A);
        mutable[0] = Rate(0, 60, 200);
        var second = TariffVersion.Create(A, V2, "TST", mutable)!;
        var after = Amount(second, Window(0, 60), A);

        Assert.Equal(100L, before.MinorUnits);
        Assert.Equal(Rate(0, 60, 100), Assert.Single(before.Slices));
        Assert.Equal(V1, before.VersionId);
        Assert.Equal(200L, after.MinorUnits);
        Assert.Equal(V2, after.VersionId);
        Assert.Equal(100L, Amount(first, Window(0, 60), A).MinorUnits);
    }

    [Fact]
    public void IdenticalLocalIdsNeverUseAnotherClubsPlanOrAnotherVenue()
    {
        var first = Version(A, V1, Rate(0, 60, 100));
        var second = Version(B, V1, Rate(0, 60, 200));
        Assert.Equal(100L, Amount(first, Window(0, 60), A).MinorUnits);
        Assert.Equal(200L, Amount(second, Window(0, 60), B).MinorUnits);
        Reject(first, Window(0, 60), B, TariffStatus.Unavailable);
        Reject(second, Window(0, 60), A, TariffStatus.Unavailable);
        Reject(first, Window(0, 60), A with { VenueId = V2 }, TariffStatus.Unavailable);
        Reject(first, Window(0, 60), A with { PlanId = V2 }, TariffStatus.Unavailable);
        Reject(first, Window(0, 60), null, TariffStatus.Unavailable);
        Reject(null, Window(0, 60), A, TariffStatus.Unavailable);
    }

    private static ScheduleWindow Window(int start, int end) => new(Day.AddMinutes(start), Day.AddMinutes(end));
    private static HourlyRate Rate(int start, int end, long minor) => new(Window(start, end), minor);
    private static TariffVersion Version(TariffScope scope, Guid id, params HourlyRate[] rates) =>
        Assert.IsType<TariffVersion>(TariffVersion.Create(scope, id, "TST", rates));

    private static TariffAmount Amount(TariffVersion version, ScheduleWindow requested, TariffScope scope)
    {
        var result = TariffCalculator.Calculate(scope, version, requested);
        Assert.Equal(TariffStatus.Priced, result.Status);
        return Assert.IsType<TariffAmount>(result.Amount);
    }

    private static void Reject(TariffVersion? version, ScheduleWindow requested, TariffScope? scope, TariffStatus expected)
    {
        var result = TariffCalculator.Calculate(scope, version, requested);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Amount);
    }
}
