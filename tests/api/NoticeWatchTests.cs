using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class NoticeWatchTests
{
    [Fact]
    public void OneSlowSampleIsQuietAndRepeatedSamplesDoNotSpam()
    {
        var watch = new NoticeObservations();
        Assert.Null(watch.Observe(false));
        Assert.Null(watch.Observe(true));
        Assert.Null(watch.Observe(false));
        Assert.Null(watch.Observe(true));
        Assert.Equal(NoticeCondition.Waiting, watch.Observe(true));
        for (var i = 0; i < 100; i++) Assert.Null(watch.Observe(true));
        Assert.Equal(NoticeCondition.Clear, watch.Observe(false));
        Assert.Null(watch.Observe(false));
        Assert.Null(watch.Observe(true));
        Assert.Equal(NoticeCondition.Waiting, watch.Observe(true));
    }

    [Fact]
    public void FailedReadsBreakTheSequenceAndNeverReportRecovery()
    {
        var watch = new NoticeObservations();
        Assert.Null(watch.Observe(true));
        Assert.Equal(NoticeCondition.Unavailable, watch.Observe(null));
        Assert.Null(watch.Observe(null));
        Assert.Null(watch.Observe(true));
        Assert.Null(watch.Observe(null));
        Assert.Null(watch.Observe(true));
        Assert.Equal(NoticeCondition.Waiting, watch.Observe(true));
        Assert.Equal(NoticeCondition.Unavailable, watch.Observe(null));
        Assert.Null(watch.Observe(null));
        Assert.Equal(NoticeCondition.Clear, watch.Observe(false));
    }
}
