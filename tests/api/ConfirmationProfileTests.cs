using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ConfirmationProfileTests
{
    [Fact]
    public void PersistedConfirmationRequiresScheduleAndAudit()
    {
        var policy = ConfirmationProfile.Resolve(ConfirmAvailabilityMode.Persisted);
        Assert.True(policy is { CheckSchedule: true, RequireEffects: true, RequirePlacement: true });
    }

    [Fact]
    public void StandProfilesAreExplicitAndNeverDisableBothChecks()
    {
        Assert.True(ConfirmationProfile.Resolve(ConfirmAvailabilityMode.D4FixtureOnly)
            is { CheckSchedule: false, RequireEffects: true, RequirePlacement: false });
        Assert.True(ConfirmationProfile.Resolve(ConfirmAvailabilityMode.D6CompanionOnly)
            is { CheckSchedule: true, RequireEffects: false, RequirePlacement: false });
        foreach (var mode in Enum.GetValues<ConfirmAvailabilityMode>())
        {
            var profile = ConfirmationProfile.Resolve(mode);
            Assert.True(profile is { CheckSchedule: true } or { RequireEffects: true });
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void UnknownProfileCannotSelectFixtureOrSkipChecks(int value) =>
        Assert.Null(ConfirmationProfile.Resolve((ConfirmAvailabilityMode)value));

    [Fact]
    public void AbsentRecorderIsNotEvidenceThatThePreviousBookingFailed()
    {
        var result = ConfirmationLookupResult.From(new(
            new(ConfirmBookingStatus.Indeterminate), ConfirmBookingPhase.EffectsUnavailable), Guid.NewGuid());
        Assert.Equal(ConfirmationLookupStatus.Indeterminate, result.Status);
        Assert.Null(result.Receipt);
    }
}
