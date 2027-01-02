using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class NoticeWatchTests
{
    private static readonly NoticeDelays Clear = new(false, false);
    private static readonly NoticeDelays Delivery = new(true, false);
    private static readonly NoticeDelays Final = new(false, true);
    private static readonly NoticeDelays Both = new(true, true);

    [Fact]
    public void OneSlowSampleIsQuietAndRepeatedSamplesDoNotSpam()
    {
        var watch = new NoticeObservations();
        Assert.Equal(default, watch.Observe(Clear));
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(default, watch.Observe(Clear));
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(NoticeCondition.Waiting, watch.Observe(Delivery).Delivery);
        for (var i = 0; i < 100; i++) Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(NoticeCondition.Clear, watch.Observe(Clear).Delivery);
        Assert.Equal(default, watch.Observe(Clear));
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(NoticeCondition.Waiting, watch.Observe(Delivery).Delivery);
    }

    [Fact]
    public void FailedReadsBreakTheSequenceAndNeverReportRecovery()
    {
        var watch = new NoticeObservations();
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(NoticeCondition.Unavailable, watch.Observe(null).Delivery);
        Assert.Equal(default, watch.Observe(null));
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(default, watch.Observe(null));
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(NoticeCondition.Waiting, watch.Observe(Delivery).Delivery);
        Assert.Equal(NoticeCondition.Unavailable, watch.Observe(null).Delivery);
        Assert.Equal(default, watch.Observe(null));
        Assert.Equal(NoticeCondition.Clear, watch.Observe(Clear).Delivery);
    }

    [Fact]
    public void TheTwoDelaysMustBeConfirmedAndClearedIndependently()
    {
        var watch = new NoticeObservations();
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(default, watch.Observe(Final));
        Assert.True(watch.Observe(Both) is (null, NoticeCondition.Waiting));
        Assert.True(watch.Observe(Both) is (NoticeCondition.Waiting, null));
        for (var i = 0; i < 100; i++) Assert.Equal(default, watch.Observe(Both));
        Assert.True(watch.Observe(Final) is (NoticeCondition.Clear, null));
        Assert.True(watch.Observe(Clear) is (null, NoticeCondition.Clear));
    }

    [Fact]
    public void MissedReadsDoNotConfirmOrClearAFinalLeaseDelay()
    {
        var watch = new NoticeObservations();
        Assert.Equal(default, watch.Observe(Final));
        Assert.True(watch.Observe(null) is (NoticeCondition.Unavailable, NoticeCondition.Unavailable));
        Assert.Equal(default, watch.Observe(Final));
        Assert.Equal(default, watch.Observe(Delivery));
        Assert.Equal(default, watch.Observe(Final));
        Assert.True(watch.Observe(Final) is (null, NoticeCondition.Waiting));
        Assert.True(watch.Observe(null) is (NoticeCondition.Unavailable, NoticeCondition.Unavailable));
        Assert.Equal(default, watch.Observe(null));
        Assert.True(watch.Observe(Clear) is (NoticeCondition.Clear, NoticeCondition.Clear));
    }
}
