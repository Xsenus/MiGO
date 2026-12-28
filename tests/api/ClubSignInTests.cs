using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubSignInTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ExpiryAndReissueInvalidateTheOldCode()
    {
        var clock = new Clock();
        var auth = new ClubSignIn(clock);
        var old = auth.Start("player", 1);
        var next = auth.Start("player", 1);
        Assert.Throws<ClubFailure>(() => auth.Verify("player", 1, old.Id, old.Inbox));
        Assert.Throws<ClubFailure>(() => auth.Verify("guest", 1, next.Id, next.Inbox));
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Throws<ClubFailure>(() => auth.Verify("player", 1, next.Id, next.Inbox));
    }

    [Fact]
    public void OneUseSessionChecksAccessAndTime()
    {
        var clock = new Clock();
        var auth = new ClubSignIn(clock);
        var attempt = auth.Start("player", 1);
        var token = auth.Publish(auth.Verify("player", 1, attempt.Id, attempt.Inbox), "");
        Assert.Throws<ClubFailure>(() => auth.Verify("player", 1, attempt.Id, attempt.Inbox));
        Assert.Equal("player", auth.Current(token, 1));
        Assert.Null(auth.Current(token, 2));
        clock.Now = clock.Now.AddMinutes(30);
        Assert.Null(auth.Current(token, 1));
    }

    [Fact]
    public void CodeAndSessionRemainValidUntilTheExclusiveDeadline()
    {
        var clock = new Clock();
        var auth = new ClubSignIn(clock);
        var attempt = auth.Start("guest", 1);
        clock.Now = clock.Now.AddMilliseconds(119999);
        var token = auth.Publish(auth.Verify("guest", 1, attempt.Id, attempt.Inbox), "");
        clock.Now = clock.Now.AddMinutes(30).AddMilliseconds(-1);
        Assert.Equal("guest", auth.Current(token, 1));
        clock.Now = clock.Now.AddMilliseconds(1);
        Assert.Null(auth.Current(token, 1));
    }

    [Fact]
    public void FailedAdmissionDoesNotRotateOrEvictAPreviousDevice()
    {
        var auth = new ClubSignIn(new Clock());
        string first = "";
        for (int i=0; i<16; i++)
        {
            var challenge = auth.Start("player",1);
            var active = auth.Publish(auth.Verify("player",1,challenge.Id,challenge.Inbox),"");
            if (i==0) first=active;
        }
        var attempt = auth.Start("guest",1);
        var candidate = auth.Verify("guest",1,attempt.Id,attempt.Inbox);
        Assert.Equal("player",auth.Current(first,1));
        Assert.Throws<ClubFailure>(() => auth.Verify("guest",1,attempt.Id,attempt.Inbox));
        var rotated = auth.Publish(candidate,first);
        Assert.Null(auth.Current(first,1));
        Assert.Equal("guest",auth.Current(rotated,1));
    }

    [Fact]
    public void CorrectFifthAttemptSucceedsOnce()
    {
        var auth = new ClubSignIn(new Clock());
        var attempt = auth.Start("player", 2);
        var wrong = attempt.Inbox == "000000" ? "999999" : "000000";
        for (int i = 0; i < 4; i++)
            Assert.Equal("wrong", Assert.Throws<ClubFailure>(
                () => auth.Verify("player", 2, attempt.Id, wrong)).Code);
        var token = auth.Publish(auth.Verify("player", 2, attempt.Id, attempt.Inbox), "");
        Assert.Equal("player", auth.Current(token, 2));
        Assert.Equal("expired", Assert.Throws<ClubFailure>(
            () => auth.Verify("player", 2, attempt.Id, attempt.Inbox)).Code);
    }

    [Fact]
    public void FifthMissInvalidatesEvenACorrectSubsequentCode()
    {
        var auth = new ClubSignIn(new Clock());
        var attempt = auth.Start("guest", 12);
        var wrong = attempt.Inbox == "000000" ? "999999" : "000000";
        for (int i = 1; i <= 5; i++)
        {
            var e = Assert.Throws<ClubFailure>(() => auth.Verify("guest", 12, attempt.Id, wrong));
            Assert.Equal(i == 5 ? "expired" : "wrong", e.Code);
        }
        Assert.Throws<ClubFailure>(() => auth.Verify("guest", 12, attempt.Id, attempt.Inbox));
    }
}
