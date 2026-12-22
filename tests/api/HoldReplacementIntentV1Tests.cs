using Xunit;
using static MiGO.Api.Tests.HoldReplacementIntentV1;

namespace MiGO.Api.Tests;

public sealed class HoldReplacementIntentV1Tests
{
    private static readonly Guid Tenant=Guid.Parse("1a020304-0506-4708-890a-0b0c0d0e0f01"),
        Subject=Guid.Parse("2a020304-0506-4708-890a-0b0c0d0e0f02"),
        Venue=Guid.Parse("3a020304-0506-4708-890a-0b0c0d0e0f03"),
        Admission=Guid.Parse("4a020304-0506-4708-890a-0b0c0d0e0f04"),
        Court=Guid.Parse("5a020304-0506-4708-890a-0b0c0d0e0f05"),
        Coach=Guid.Parse("6a020304-0506-4708-890a-0b0c0d0e0f06");
    private static readonly Demand Intent=new(new(Tenant,Subject,Venue,Admission),new(Court,0,60),new(Coach,86400,1),
        new DateTimeOffset(2044,2,1,12,0,0,TimeSpan.Zero).AddTicks(1234560),
        new DateTimeOffset(2044,2,1,13,0,0,TimeSpan.Zero).AddTicks(6543210));

    // Независимые векторы: RFC uuid bytes, Python struct.pack(">qq4i") и hashlib.sha256; не вычислены этим кодеком.
    private const string PrefixVector="6d69676f2f686f6c642d7265706c6163652f696e74656e742f763100"+
        "1a02030405064708890a0b0c0d0e0f012a02030405064708890a0b0c0d0e0f02"+
        "3a02030405064708890a0b0c0d0e0f034a02030405064708890a0b0c0d0e0f04"+
        "5a02030405064708890a0b0c0d0e0f056a02030405064708890a0b0c0d0e0f06";
    private const string BufferVector="000000000000003c0001518000000001";

    [Fact]
    public void NetworkByteOrderAndPositiveOrNegativeUnixEpochVectorsArePinned()
    {
        Assert.Equal("hold_replace",Operation);
        Assert.Equal(PrefixVector+"00084e5842e5b24000084e5919816ff1"+BufferVector,Hex(IntentFrame(Intent)));
        Assert.Equal("92fb64249c7a27d6a781a2118efbb4fbf71053e59d30a5496d8db0030bd604bc",Hex(Fingerprint(Intent)));
        var epoch=DateTimeOffset.UnixEpoch;
        var bothSides=Intent with{Start=epoch.AddTicks(-10),End=epoch.AddTicks(10)};
        Assert.Equal(PrefixVector+"ffffffffffffffff0000000000000001"+BufferVector,Hex(IntentFrame(bothSides)));
        Assert.Equal("8f7d08e7e650e8106125228557305ae52d3ab5eb74c3f9fa484e00c2a3e3baa6",Hex(Fingerprint(bothSides)));
    }

    [Fact]
    public void KeyIsOpaqueCaseSensitiveAndDoesNotAddVenueOrAdmissionToItsNamespace()
    {
        Assert.Equal("6d69676f2f686f6c642d7265706c6163652f6b65792f763100666978747572652d4b65795f3432",
            Hex(KeyFrame("fixture-Key_42")));
        Assert.Equal("2e33bc98e67b3d7d2211b09994773c7133c74c557f8e2787d93891d0f138fa52",Hex(KeyDigest("fixture-Key_42")));
        Assert.Equal("3be361b73e341d50d59bc718ad66d948326ce3b9368a4f40e9985b80adf305ad",Hex(KeyDigest("fixture-key_42")));
        Assert.NotEqual(Hex(KeyDigest("fixture-Key_42")),Hex(Fingerprint(Intent)));
        Assert.Null(KeyDigest(null));
        Assert.Null(KeyDigest(string.Empty));
        Assert.Null(KeyDigest("fixture.Key"));
        Assert.Null(KeyDigest("fixture-К"));
        Assert.Null(KeyDigest("fixture-key "));
        Assert.Null(KeyDigest(" fixture-key"));
        Assert.Null(KeyDigest("fixture\0key"));
        Assert.NotNull(KeyDigest("a"));
        Assert.NotNull(KeyDigest(new string('a',64)));
        Assert.Null(KeyDigest(new string('a',65)));
    }

    [Fact]
    public void SameAbsoluteInstantsUseTheSameIntentButSubMicrosecondValuesAreRejected()
    {
        Assert.Equal(Hex(Fingerprint(Intent)),Hex(Fingerprint(Intent with
        {
            Start=Intent.Start.ToOffset(TimeSpan.FromHours(7)),End=Intent.End.ToOffset(TimeSpan.FromHours(-5))
        })));
        Assert.Null(Fingerprint(Intent with{Start=Intent.Start.AddTicks(1)}));
        Assert.Null(Fingerprint(Intent with{End=Intent.End.AddTicks(-1)}));
        Assert.NotEqual(Hex(Fingerprint(Intent)),Hex(Fingerprint(Intent with{End=Intent.End.AddTicks(10)})));
    }

    [Fact]
    public void EveryScopeResourceAndBufferFieldContributesToTheCanonicalIntent()
    {
        var another=Guid.Parse("7a020304-0506-4708-890a-0b0c0d0e0f07");
        var different=new[]{
            Intent with{Scope=Intent.Scope with{Tenant=another}},
            Intent with{Scope=Intent.Scope with{Subject=another}},
            Intent with{Scope=Intent.Scope with{Venue=another}},
            Intent with{Scope=Intent.Scope with{Admission=another}},
            Intent with{Court=Intent.Court with{Id=another}},
            Intent with{Coach=Intent.Coach with{Id=another}},
            Intent with{Court=Intent.Coach,Coach=Intent.Court},
            Intent with{Court=Intent.Court with{Before=1}},
            Intent with{Court=Intent.Court with{After=61}},
            Intent with{Coach=Intent.Coach with{Before=86399}},
            Intent with{Coach=Intent.Coach with{After=0}},
            Intent with{Start=Intent.Start.AddTicks(10)},
            Intent with{Start=Intent.Start.AddTicks(-10)},
            Intent with{End=Intent.End.AddTicks(10)},
            Intent with{End=Intent.End.AddTicks(-10)}
        };
        var hashes=different.Select(d=>Hex(Fingerprint(d))).ToArray();
        Assert.DoesNotContain(Hex(Fingerprint(Intent)),hashes);
        Assert.Equal(different.Length,hashes.Distinct().Count());
    }

    [Fact]
    public void MalformedTypedPairWindowScopeAndBuffersAreNotCanonicalized()
    {
        Assert.Null(Fingerprint(Intent with{Scope=Intent.Scope with{Admission=Guid.Empty}}));
        Assert.Null(Fingerprint(Intent with{Scope=Intent.Scope with{Tenant=Guid.Empty}}));
        Assert.Null(Fingerprint(Intent with{Coach=Intent.Coach with{Id=Court}}));
        Assert.Null(Fingerprint(Intent with{Coach=Intent.Coach with{Id=Guid.Empty}}));
        Assert.Null(Fingerprint(Intent with{Court=Intent.Court with{Before=-1}}));
        Assert.Null(Fingerprint(Intent with{Court=Intent.Court with{After=86401}}));
        Assert.Null(Fingerprint(Intent with{Coach=Intent.Coach with{Before=86401}}));
        Assert.Null(Fingerprint(Intent with{Coach=Intent.Coach with{After=-1}}));
        Assert.Null(Fingerprint(Intent with{End=Intent.Start}));
        Assert.Null(Fingerprint(Intent with{Start=Intent.End,End=Intent.Start}));
        Assert.Null(Fingerprint(Intent with{Start=DateTimeOffset.MinValue.AddSeconds(1)}));
        var maxMicrosecond=new DateTimeOffset(DateTime.MaxValue.Ticks-DateTime.MaxValue.Ticks%10,TimeSpan.Zero);
        Assert.Null(Fingerprint(Intent with{End=maxMicrosecond}));
    }

    [Fact]
    public void ExactFiniteCutoffsAreNotRoundedOrReinterpretedAsRetention()
    {
        var bare=Intent with {Court=new(Court,0,0),Coach=new(Coach,0,0)};
        var min=DateTimeOffset.MinValue.AddTicks(10);
        var max=new DateTimeOffset(DateTime.MaxValue.Ticks-DateTime.MaxValue.Ticks%10,TimeSpan.Zero);
        Assert.NotNull(Fingerprint(bare with{Start=min,End=min.AddTicks(10)}));
        Assert.Null(Fingerprint(bare with{Start=min.AddTicks(-10),End=min.AddTicks(10)}));
        Assert.NotNull(Fingerprint(bare with{Start=max.AddTicks(-10),End=max}));
        Assert.Null(Fingerprint(bare with{Start=max.AddTicks(-10),End=max.AddTicks(1)}));
    }

    private static string Hex(byte[]? bytes)=>Convert.ToHexStringLower(bytes??throw new InvalidOperationException("Не получен digest в валидном fixture."));
}
