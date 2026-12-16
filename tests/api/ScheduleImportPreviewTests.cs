using System.Text.Json;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ScheduleImportPreviewTests
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Court = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Day = new(2027, 1, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublishedTemplateRunsAndCrossKindOverlapIsIntentional()
    {
        var report = ScheduleImportPreview.Analyze(Scope(A), ScheduleImportTemplate.Example);
        Assert.Equal(ScheduleImportState.PreviewReady, report.State);
        Assert.Equal(3, report.Candidates);
        Assert.Equal(0, report.Errors);
        Assert.Equal([2, 3, 4], report.Lines.Select(line => line.Number));
        Assert.All(report.Lines, line => Assert.Equal(ScheduleImportCode.Candidate, line.Code));
    }

    [Fact]
    public void CanonicalRepeatsIgnoreUtcSpellingButNotRuleKind()
    {
        var scope = Scope(A);
        var openings = new List<ScheduleWindow> { new(Day.AddHours(9).ToOffset(TimeSpan.FromHours(3)), Day.AddHours(17)) };
        scope = scope with { Policy = scope.Policy with { Openings = openings } };
        var input = File(Opening, "opening;2027-01-12T09:00:00+00:00;2027-01-12T17:00:00+00:00",
            "break;2027-01-12T09:00:00Z;2027-01-12T17:00:00+00:00",
            "break;2027-01-12T09:00:00+00:00;2027-01-12T17:00:00Z",
            "closed;2027-01-12T09:00:00Z;2027-01-12T17:00:00Z");

        var report = ScheduleImportPreview.Analyze(scope, input);
        Assert.Equal(ScheduleImportState.PreviewReady, report.State);
        Assert.Equal(2, report.Candidates);
        Assert.Equal(1, report.AlreadyInPolicy);
        Assert.Equal(2, report.Repeats);
        Assert.Equal(
            [
                new(2, ScheduleImportCode.AlreadyInPolicy), new(3, ScheduleImportCode.RepeatInFile, 2),
                new(4, ScheduleImportCode.Candidate), new(5, ScheduleImportCode.RepeatInFile, 4),
                new(6, ScheduleImportCode.Candidate)
            ], report.Lines);

        var sameAgain = ScheduleImportPreview.Analyze(scope, input);
        Assert.Equal(report.Lines, sameAgain.Lines);
        Assert.Equal(TimeSpan.FromHours(3), Assert.Single(openings).Start.Offset);
        Assert.Empty(scope.Policy.Breaks);
        Assert.Empty(scope.Policy.ClosedExceptions);
    }

    [Fact]
    public void DateTimeAndIntervalErrorsDoNotProvidePartialApproval()
    {
        var report = ScheduleImportPreview.Analyze(Scope(A), File(Opening,
            "opening;2027-02-29T09:00:00Z;2027-01-12T17:00:00Z",
            "opening;2027-01-12T09:00:00;2027-01-12T17:00:00Z",
            "opening;2027-01-12T09:00:00+03:00;2027-01-12T17:00:00Z",
            "opening;2027-01-12T09:00:00-00:00;2027-01-12T17:00:00Z",
            "opening;2027-01-12T09:00:00Z;2027-01-12T09:00:00+00:00",
            "opening;2027-01-12T17:00:00Z;2027-01-12T09:00:00Z",
            "opening;2027-01-12T09:00:00Z;2027-01-12T24:00:00Z"));
        Assert.Equal(ScheduleImportState.NeedsCorrection, report.State);
        Assert.Equal(1, report.Candidates);
        Assert.Equal(7, report.Errors);
        Assert.Equal(
            [
                new(2, ScheduleImportCode.Candidate),
                new(3, ScheduleImportCode.InvalidUtc), new(4, ScheduleImportCode.InvalidUtc),
                new(5, ScheduleImportCode.InvalidUtc), new(6, ScheduleImportCode.InvalidUtc),
                new(7, ScheduleImportCode.InvalidInterval), new(8, ScheduleImportCode.InvalidInterval),
                new(9, ScheduleImportCode.InvalidUtc)
            ], report.Lines);
        Assert.Contains("позже начала", report.Lines[6].Message);
    }

    [Fact]
    public void HorizonRequiresBothEdgesWhilstHalfOpenBoundaryIsValid()
    {
        var scope = Scope(A);
        scope = scope with { Policy = scope.Policy with { Horizon = new(Day.AddHours(9), Day.AddHours(17)) } };
        var report = ScheduleImportPreview.Analyze(scope, File(Opening,
            "break;2027-01-12T08:59:59Z;2027-01-12T09:00:01Z",
            "closed;2027-01-12T16:59:59Z;2027-01-12T17:00:01Z",
            "opening;2027-01-12T17:00:00Z;2027-01-12T17:00:01Z"));
        Assert.Equal(ScheduleImportState.NeedsCorrection, report.State);
        Assert.Equal(
            [
                new(2, ScheduleImportCode.Candidate), new(3, ScheduleImportCode.OutsideHorizon),
                new(4, ScheduleImportCode.OutsideHorizon), new(5, ScheduleImportCode.OutsideHorizon)
            ], report.Lines);
    }

    [Fact]
    public void RejectsUnexpectedColumnsSeparatorsAndKindWithoutEchoingInput()
    {
        const string rawMarker = "fixture-private-cell";
        var report = ScheduleImportPreview.Analyze(Scope(A), File(Opening + ";" + rawMarker,
            "opening,2027-01-12T09:00:00Z,2027-01-12T17:00:00Z",
            "opening;2027-01-12T09:00:00Z,2027-01-12T17:00:00Z",
            "\"opening;broken\";2027-01-12T09:00:00Z;2027-01-12T17:00:00Z",
            rawMarker + ";2027-01-12T09:00:00Z;2027-01-12T17:00:00Z",
            "repair;2027-01-12T09:00:00Z;2027-01-12T17:00:00Z", "", Opening));
        Assert.Equal(ScheduleImportState.NeedsCorrection, report.State);
        Assert.Equal(
            [
                new(2, ScheduleImportCode.InvalidColumns), new(3, ScheduleImportCode.InvalidColumns),
                new(4, ScheduleImportCode.InvalidColumns), new(5, ScheduleImportCode.InvalidColumns),
                new(6, ScheduleImportCode.InvalidKind), new(7, ScheduleImportCode.InvalidKind),
                new(8, ScheduleImportCode.InvalidColumns), new(9, ScheduleImportCode.Candidate)
            ], report.Lines);
        Assert.DoesNotContain(rawMarker, JsonSerializer.Serialize(report));
        Assert.All(report.Lines, line => Assert.DoesNotContain(rawMarker, line.Message));

        foreach (var badHeader in new[] { "kind,start_utc,end_utc", "kind;start_utc,end_utc", "kind;start_utc;end_utc;tenant_id",
                     "start_utc;end_utc;kind", "kind;start_utc;end_utc " })
        {
            Assert.Equal(new(1, ScheduleImportCode.InvalidHeader),
                Assert.Single(ScheduleImportPreview.Analyze(Scope(A), badHeader + "\n" + Opening).Lines));
        }
    }

    [Fact]
    public void AllowsBomAndCrLfButRequiresHeaderAndData()
    {
        var crlf = "\uFEFF" + ScheduleImportTemplate.Header + "\r\n" + Opening + "\r\n" + Opening + "\r\n";
        var report = ScheduleImportPreview.Analyze(Scope(A), crlf);
        Assert.Equal(ScheduleImportState.PreviewReady, report.State);
        Assert.Equal([new(2, ScheduleImportCode.Candidate), new(3, ScheduleImportCode.RepeatInFile, 2)], report.Lines);
        Assert.Equal(new(1, ScheduleImportCode.InvalidHeader),
            Assert.Single(ScheduleImportPreview.Analyze(Scope(A), null).Lines));
        Assert.Equal(new(2, ScheduleImportCode.NoRows),
            Assert.Single(ScheduleImportPreview.Analyze(Scope(A), ScheduleImportTemplate.Header + "\n").Lines));
    }

    [Fact]
    public void BareCarriageReturnReportsItsPhysicalLineAndNeverEchoesIt()
    {
        const string marker = "fixture-raw-cell";
        var mixed = ScheduleImportTemplate.Header + "\r\n" + Opening + "\n" + marker + "\r" + Opening;
        var report = ScheduleImportPreview.Analyze(Scope(A), mixed);
        Assert.Equal(ScheduleImportState.NeedsCorrection, report.State);
        Assert.Equal(0, report.Candidates);
        Assert.Equal(new(3, ScheduleImportCode.InvalidLineEnding), Assert.Single(report.Lines));
        Assert.Contains("одиночного CR", report.Lines[0].Message);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(report));
        Assert.Equal(new(1, ScheduleImportCode.InvalidLineEnding),
            Assert.Single(ScheduleImportPreview.Analyze(Scope(A), ScheduleImportTemplate.Header + "\r" + Opening).Lines));
        Assert.Equal(new(2, ScheduleImportCode.InvalidLineEnding),
            Assert.Single(ScheduleImportPreview.Analyze(Scope(A), File(Opening) + "\r").Lines));
    }

    [Fact]
    public void ByteIndependentTextAndPhysicalRowLimitsStopTheWholePreview()
    {
        var scope = Scope(A);
        var size = ScheduleImportPreview.Analyze(scope, new string('a', 32_769));
        Assert.Equal(ScheduleImportState.NeedsCorrection, size.State);
        Assert.Equal(new(null, ScheduleImportCode.InputTooLarge), Assert.Single(size.Lines));

        var max = ScheduleImportPreview.Analyze(scope, File(Enumerable.Repeat(Opening, 256).ToArray()));
        Assert.Equal(ScheduleImportState.PreviewReady, max.State);
        Assert.Equal(256, max.Lines.Count);
        Assert.Equal(255, max.Repeats);
        Assert.Equal(1, max.Candidates);

        var overflow = ScheduleImportPreview.Analyze(scope, File(Enumerable.Repeat(Opening, 257).ToArray()));
        Assert.Equal(ScheduleImportState.NeedsCorrection, overflow.State);
        Assert.Equal(new(258, ScheduleImportCode.TooManyRows), Assert.Single(overflow.Lines));
        Assert.Equal(0, overflow.Candidates);
    }

    [Fact]
    public void PolicyCapacityCountsExistingAndOnlyDistinctValidCandidates()
    {
        var scope = Scope(A);
        scope = scope with
        {
            Policy = scope.Policy with
            {
                Breaks = Enumerable.Range(0, 255)
                    .Select(minute => new ScheduleWindow(Day.AddMinutes(minute), Day.AddMinutes(minute + 1))).ToArray()
            }
        };
        var report = ScheduleImportPreview.Analyze(scope, File(Opening, Opening,
            "closed;2027-01-12T15:00:00Z;2027-01-12T17:00:00Z",
            "closed;2027-01-12T15:00:00+00:00;2027-01-12T17:00:00+00:00", Opening));
        Assert.Equal(ScheduleImportState.NeedsCorrection, report.State);
        Assert.Equal(1, report.Candidates);
        Assert.Equal(1, report.Errors);
        Assert.Equal(
            [
                new(2, ScheduleImportCode.Candidate), new(3, ScheduleImportCode.RepeatInFile, 2),
                new(4, ScheduleImportCode.PolicyCapacityExceeded), new(5, ScheduleImportCode.RepeatInFile, 4),
                new(6, ScheduleImportCode.RepeatInFile, 2)
            ], report.Lines);
        Assert.Equal(255, scope.Policy.Breaks.Count);
    }

    [Fact]
    public void SameLocalIdentifiersUseOnlyThePolicySuppliedByTheAuthorizedScope()
    {
        var scopeA = Scope(A);
        scopeA = scopeA with
        {
            Policy = scopeA.Policy with { Openings = [new(Day.AddHours(9), Day.AddHours(17))] }
        };
        var scopeB = Scope(B);
        Assert.Equal(ScheduleImportState.NoChanges, ScheduleImportPreview.Analyze(scopeA, File(Opening)).State);
        Assert.Equal(ScheduleImportState.PreviewReady, ScheduleImportPreview.Analyze(scopeB, File(Opening)).State);

        foreach (var invalid in new ScheduleReadScope?[] { null, scopeB with { Policy = scopeA.Policy } })
        {
            var report = ScheduleImportPreview.Analyze(invalid, File(Opening));
            Assert.Equal(ScheduleImportState.Unavailable, report.State);
            Assert.Empty(report.Lines);
        }
    }

    private const string Opening = "opening;2027-01-12T09:00:00Z;2027-01-12T17:00:00Z";
    private static string File(params string[] rows) => ScheduleImportTemplate.Header + "\n" + string.Join('\n', rows);
    private static ScheduleReadScope Scope(Guid tenant) =>
        new(new(tenant, Court), new(tenant, Venue, new(Day, Day.AddDays(1)), [], [], []));
}
