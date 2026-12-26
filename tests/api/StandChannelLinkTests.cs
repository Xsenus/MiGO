using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandChannelLinkTests
{
    private static readonly DateTimeOffset Start = new(2027, 2, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Age = TimeSpan.FromMinutes(2);
    private const long User = 4500000123456;
    private const string Profile = """{"id":4500000123456,"first_name":"Тест + 3% & =","is_bot":false}""";
    private static readonly Guid Subject = Guid.NewGuid();
    private static readonly Guid Installation = Guid.NewGuid();
    private static readonly Guid Intent = Guid.NewGuid();
    private static readonly StandSessionSelection A = new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid()));
    private static readonly StandSessionSelection B = new(Guid.NewGuid(), new(Guid.NewGuid(), A.Scope.AccountId));

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static StandChannelInstallation Registration(StandIdentityProvider provider, Guid id, Guid tenant,
        byte[] key) => new(provider, id, tenant, Age, key, new Dictionary<long,Guid> { [User] = Subject });

    private sealed class Fixture
    {
        internal readonly Clock Time = new();
        internal readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
        internal readonly byte[] OtherKey = RandomNumberGenerator.GetBytes(32);
        internal readonly Guid OtherInstallation = Guid.NewGuid();
        internal readonly StandExternalIdentity Identity;
        internal readonly StandIdentityBoundary Boundary;
        internal readonly StandChannelLinks Links;

        internal Fixture(StandIdentityProvider provider)
        {
            Identity = new(provider, Installation, Subject);
            var end = Start.AddMinutes(6);
            Boundary = new(Time, [new(A, Start.AddMinutes(-1), end), new(B, Start.AddMinutes(-1), end)],
                [A.Scope, B.Scope], [new(Intent, A, Identity, Start, end)]);
            Links = new(Boundary, [Registration(provider, Installation, A.Scope.TenantId, Key),
                Registration(provider, OtherInstallation, B.Scope.TenantId, OtherKey)]);
        }

        internal bool Confirm(string? data) => Links.Confirm(A, Intent, Identity.Provider, Installation, data);
    }

    [Theory]
    [InlineData("Max", "coach")]
    [InlineData("Telegram", "finance")]
    [InlineData("Max", "admin")]
    public void RecoveryClientProvesTheSameSubjectTwiceBeforeTheDeadline(string provider,string actor)
    {
        var f = new Fixture(Enum.Parse<StandIdentityProvider>(provider));
        var target = new StaffSubject(actor,1,A.Scope.AccountId);
        var config = new { Provider=provider, Tenant=A.Scope.TenantId, Installation, Key=Convert.ToHexString(f.Key),
            Subjects=new Dictionary<long,Guid> { [User]=Subject },
            Accounts=new Dictionary<Guid,StaffSubject> { [Subject]=target } };
        var routes = new ClubRecoveryApprovals(JsonSerializer.Serialize(new[] {config}));
        var end = Start.AddMinutes(1);
        var first = Launch(f.Key,purpose:"recover_view_");
        var consent = Launch(f.Key,purpose:"recover_new_");
        Assert.True(routes.CanStart(provider));
        Assert.False(routes.CanStart("Other"));
        Assert.Null(routes.Review(provider,Intent,consent,Start,end,Start));
        Assert.Null(routes.Review(provider,Intent,first,Start.AddTicks(1),end,Start.AddSeconds(1)));
        Assert.Null(routes.Review(provider,Intent,first,Start,end,end));
        var (proof,subject) = routes.Review(provider,Intent,first,Start,end,Start)!.Value;
        Assert.Equal(target,subject);
        Assert.True(routes.Replaces(proof,Intent,consent,Start,end.AddTicks(-1)));
        Assert.False(routes.Replaces(proof,Intent,consent,Start,end));
        Assert.False(routes.Replaces(proof,Intent,consent,Start.AddTicks(1),Start.AddSeconds(1)));
        Assert.False(routes.Replaces(proof,Intent,first,Start,Start));
        Assert.False(routes.Replaces(proof,Guid.NewGuid(),consent,Start,Start));
        Assert.False(routes.Replaces(proof with {Tenant=B.Scope.TenantId},Intent,consent,Start,Start));
        Assert.False(routes.Replaces(proof,Intent,Launch(f.Key,recovery:true),Start,Start));
        Assert.Null(routes.Verify(A.Scope.TenantId,Intent,f.Identity,consent,Start,end,Start));
        var owner = config with { Accounts = new() { [Subject]=target with {Actor="owner"} } };
        Assert.Null(new ClubRecoveryApprovals(JsonSerializer.Serialize(new[] {owner}))
            .Review(provider,Intent,first,Start,end,Start));
        foreach (var malformed in new[] {
            config with { Accounts = new() },
            config with { Accounts = new() { [Guid.NewGuid()]=target } },
            config with { Accounts = new() { [Subject]=target with {Account=Guid.Empty} } },
            config with { Accounts = new() { [Subject]=target with {Actor="guest"} } } })
            Assert.Throws<JsonException>(()=>new ClubRecoveryApprovals(JsonSerializer.Serialize(new[] {malformed})));
    }

    [Theory]
    [InlineData("Max")]
    [InlineData("Telegram")]
    public void LinkClientRequiresTheExactRegisteredAssignment(string name)
    {
        var provider = Enum.Parse<StandIdentityProvider>(name);
        var f = new Fixture(provider);
        var config = new { Provider=provider.ToString(), Tenant=A.Scope.TenantId, Installation,
            Key=Convert.ToHexString(f.Key), Subjects=new Dictionary<long,Guid> { [User]=Subject },
            Accounts=new Dictionary<Guid,StaffSubject> { [Subject]=new("coach",4,A.Scope.AccountId) } };
        var routes = new ClubRecoveryApprovals(JsonSerializer.Serialize(new[] {config}));
        var verifier = routes.LinkVerifier(A.Scope,"coach",f.Identity);
        Assert.NotNull(verifier);
        Assert.NotNull(verifier.Verify(A,Intent,provider,Installation,Launch(f.Key)));
        Assert.Null(verifier.Verify(A,Intent,provider,Installation,Launch(f.Key,purpose:"recover_view_")));
        Assert.Null(routes.LinkVerifier(A.Scope,"finance",f.Identity));
        Assert.Null(routes.LinkVerifier(A.Scope with { AccountId=Guid.NewGuid() },"coach",f.Identity));
        Assert.Null(routes.LinkVerifier(A.Scope with { TenantId=B.Scope.TenantId },"coach",f.Identity));
        Assert.Null(routes.LinkVerifier(A.Scope,"coach",f.Identity with { InstallationId=f.OtherInstallation }));
        Assert.Null(routes.LinkVerifier(A.Scope,"coach",f.Identity with { SubjectId=Guid.NewGuid() }));
    }

    // Independent issuer for a fixed synthetic example. Compose the canonical text explicitly.
    private static string Launch(byte[] key, string? date = null, string? user = Profile, Guid? nonce = null,
        bool signIn = false, bool recovery = false, string? purpose = null)
    {
        date ??= Start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var start = (purpose ?? (recovery ? "recover_" : signIn ? "signin_" : "")) + (nonce ?? Intent).ToString("N");
        string text = $"auth_date={date}\nquery_id=Test=2\nsignature=extra\nstart_param={start}";
        if (user is not null) text += $"\nuser={user}";
        using var derive = new HMACSHA256("WebAppData"u8.ToArray());
        using var sign = new HMACSHA256(derive.ComputeHash(key));
        var tag = Convert.ToHexStringLower(sign.ComputeHash(Encoding.UTF8.GetBytes(text)));
        string profile = user is null ? "" : "&user=" + Uri.EscapeDataString(user).Replace("%20", "+");
        return $"signature=extra&hash={tag}{profile}&start_param={start}&query_id=Test%3D2&auth_date={date}";
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryRequiresItsOwnPurposeAndExactPreconfirmedChannel(bool telegram)
    {
        var provider = telegram ? StandIdentityProvider.Telegram : StandIdentityProvider.Max;
        var f = new Fixture(provider);
        var tenant = A.Scope.TenantId;
        var verifier = new StandChannelVerifier([Registration(provider,Installation,tenant,f.Key),
            Registration(provider,f.OtherInstallation,B.Scope.TenantId,f.OtherKey)]);
        var launch = Launch(f.Key,recovery:true);
        Assert.False(f.Confirm(launch));
        Assert.Null(verifier.VerifySignIn(tenant,Intent,provider,Installation,launch));
        Assert.Null(verifier.VerifyRecovery(tenant,Intent,f.Identity,Launch(f.Key)));
        Assert.Null(verifier.VerifyRecovery(tenant,Intent,f.Identity,Launch(f.Key,signIn:true)));
        Assert.Null(verifier.VerifyRecovery(tenant,Guid.Empty,f.Identity,Launch(f.Key,nonce:Guid.Empty,recovery:true)));
        Assert.Null(verifier.VerifyRecovery(tenant,Guid.NewGuid(),f.Identity,launch));
        Assert.Null(verifier.VerifyRecovery(B.Scope.TenantId,Intent,f.Identity,launch));
        Assert.Null(verifier.VerifyRecovery(tenant,Intent,f.Identity with { SubjectId=Guid.NewGuid() },launch));
        Assert.Null(verifier.VerifyRecovery(tenant,Intent,f.Identity with { InstallationId=f.OtherInstallation },launch));
        Assert.Null(verifier.VerifyRecovery(tenant,Intent,f.Identity,Launch(f.OtherKey,recovery:true)));
        var proof = verifier.VerifyRecovery(tenant,Intent,f.Identity,launch);
        Assert.NotNull(proof);
        Assert.Equal(tenant,proof.Tenant);
        Assert.Equal(Intent,proof.Challenge);
        Assert.Equal(f.Identity,proof.Identity);
        Assert.Equal(Start,proof.OccurredAt);
        Assert.Equal(Start+Age,proof.ExpiresAt);
        Assert.False(f.Boundary.HasConfirmedLink(A,f.Identity));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SeparateApprovalRequiresARegisteredRouteAndTheIntersectionOfBothWindows(bool telegram)
    {
        var provider = telegram ? StandIdentityProvider.Telegram : StandIdentityProvider.Max;
        var f = new Fixture(provider);
        var tenant = A.Scope.TenantId;
        var routes = new ClubRecoveryApprovals(JsonSerializer.Serialize(new[] { new {
            Provider=provider.ToString(), Tenant=tenant, Installation, Key=Convert.ToHexString(f.Key),
            Subjects=new Dictionary<long,Guid> { [User]=Subject }
        } }));
        Assert.True(routes.Registered(tenant,f.Identity));
        Assert.False(routes.Registered(B.Scope.TenantId,f.Identity));
        Assert.False(routes.Registered(tenant,f.Identity with { InstallationId=f.OtherInstallation }));
        var launch = Launch(f.Key,recovery:true);
        var end = Start.AddSeconds(35);
        StandVerifiedRecovery? Check(DateTimeOffset created,DateTimeOffset expires,DateTimeOffset now) =>
            routes.Verify(tenant,Intent,f.Identity,launch,created,expires,now);
        Assert.NotNull(Check(Start,end,Start));
        Assert.NotNull(Check(Start.AddTicks(-1),end,end.AddTicks(-1)));
        Assert.Null(Check(Start,end,end));
        Assert.Null(Check(Start.AddTicks(1),end,Start.AddSeconds(1)));
        Assert.Null(Check(Start.AddSeconds(-2),end,Start.AddTicks(-1)));
        Assert.Null(Check(Start,Start.AddMinutes(2),Start.AddMinutes(1)));
        Assert.Null(routes.Verify(tenant,Guid.NewGuid(),f.Identity,launch,Start,end,Start));
        Assert.Null(routes.Verify(tenant,Intent,f.Identity,Launch(f.Key,signIn:true),Start,end,Start));
    }

    [Fact]
    public void IndependentModeNeverFallsBackToSimulationForAnInvalidRegistry()
    {
        var key=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var row=new { Provider="Max", Tenant=A.Scope.TenantId, Installation, Key=key,
            Subjects=new Dictionary<long,Guid> { [User]=Subject } };
        static ClubRecoveryApprovals Load(params object[] entries) => new(JsonSerializer.Serialize(entries));
        Assert.Throws<JsonException>(()=>Load());
        Assert.Throws<JsonException>(()=>Load(row,row));
        Assert.Throws<JsonException>(()=>Load(row with { Provider="Other" }));
        Assert.Throws<JsonException>(()=>Load(row with { Key="invalid" }));
        Assert.Throws<JsonException>(()=>Load(row with { Subjects=new() }));
        Assert.Throws<JsonException>(()=>Load(row,row with { Provider="Telegram", Tenant=B.Scope.TenantId }));
        Assert.Throws<ArgumentException>(()=>Load(row,row with { Provider="Telegram" }));
        Assert.Throws<ArgumentException>(()=>Load(row with { Installation=Guid.Empty }));
    }

    [Fact]
    public void SignInAndLinkingHaveDisjointSignedPurposes()
    {
        foreach (var provider in new[] { StandIdentityProvider.Max, StandIdentityProvider.Telegram })
        {
            var f = new Fixture(provider);
            var verifier = new StandChannelVerifier([Registration(provider,Installation,A.Scope.TenantId,f.Key)]);
            var signed = Launch(f.Key,signIn:true);
            var tenant = A.Scope.TenantId;
            var other = provider == StandIdentityProvider.Max ? StandIdentityProvider.Telegram : StandIdentityProvider.Max;
            Assert.False(f.Confirm(signed));
            Assert.False(f.Confirm(signed.Replace("signin_", "")));
            Assert.Null(verifier.VerifySignIn(tenant,Intent,provider,Installation,Launch(f.Key)));
            Assert.Null(verifier.VerifySignIn(tenant,Intent,provider,Installation,signed.Replace("signin_", "")));
            Assert.Null(verifier.VerifySignIn(tenant,Guid.NewGuid(),provider,Installation,signed));
            Assert.Null(verifier.VerifySignIn(tenant,Guid.Empty,provider,Installation,Launch(f.Key,nonce:Guid.Empty,signIn:true)));
            Assert.Null(verifier.VerifySignIn(B.Scope.TenantId,Intent,provider,Installation,signed));
            Assert.Null(verifier.VerifySignIn(tenant,Intent,other,Installation,signed));
            Assert.Null(verifier.VerifySignIn(tenant,Intent,provider,f.OtherInstallation,signed));
            Assert.Null(verifier.VerifySignIn(tenant,Intent,provider,Installation,Launch(f.OtherKey,signIn:true)));
            var proof = verifier.VerifySignIn(tenant,Intent,provider,Installation,signed);
            Assert.NotNull(proof);
            Assert.Equal(tenant,proof.Tenant);
            Assert.Equal(f.Identity,proof.Identity);
            Assert.Equal(Intent,proof.Challenge);
            Assert.Equal(Start,proof.OccurredAt);
            Assert.Equal(Start+Age,proof.ExpiresAt);
            Assert.False(f.Boundary.HasConfirmedLink(A, f.Identity));
            Assert.True(f.Confirm(Launch(f.Key)));
        }
    }

    [Fact]
    public void TelegramConfirmsOnlyTheIntendedCurrentMembership() => Exercise(StandIdentityProvider.Telegram);

    [Fact]
    public void MaxConfirmsOnlyTheIntendedCurrentMembership() => Exercise(StandIdentityProvider.Max);

    private static void Exercise(StandIdentityProvider provider)
    {
        var f = new Fixture(provider);
        var launch = Launch(f.Key);
        var other = provider == StandIdentityProvider.Max ? StandIdentityProvider.Telegram : StandIdentityProvider.Max;
        Assert.False(f.Links.Confirm(A, Intent, other, Installation, launch));
        Assert.False(f.Links.Confirm(B, Intent, provider, Installation, launch));
        Assert.False(f.Links.Confirm(A, Intent, provider, f.OtherInstallation, Launch(f.OtherKey)));
        Assert.False(f.Links.Confirm(B, Intent, provider, f.OtherInstallation, Launch(f.OtherKey)));
        Assert.False(f.Links.Confirm(A with { SessionId = B.SessionId }, Intent, provider, Installation, launch));
        Assert.False(f.Links.Confirm(A, Guid.NewGuid(), provider, Installation, launch));
        Assert.False(f.Confirm(Launch(f.Key, nonce: Guid.NewGuid())));
        Assert.False(f.Confirm(Launch(f.OtherKey)));
        Assert.False(f.Confirm(launch.Replace("signature=extra", "signature=changed")));
        Assert.False(f.Confirm(launch.Replace("Test%3D2", "Test%3D3")));
        Assert.False(f.Boundary.HasConfirmedLink(A, f.Identity));
        Assert.True(f.Confirm(launch));
        Assert.False(f.Confirm(launch.Replace("+", "%20")));
        Assert.True(f.Boundary.HasConfirmedLink(A, f.Identity));
        Assert.False(f.Boundary.HasConfirmedLink(A, f.Identity with { Provider = other }));
        Assert.False(f.Boundary.HasConfirmedLink(A, f.Identity with { InstallationId = f.OtherInstallation }));
        f.Boundary.RevokeMembership(A.Scope);
        Assert.False(f.Boundary.HasConfirmedLink(A, f.Identity));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrustedTimeIncludesStartExcludesExpiryAndNeverExtendsRevokedSessions(bool telegram)
    {
        var provider = telegram ? StandIdentityProvider.Telegram : StandIdentityProvider.Max;
        var f = new Fixture(provider);
        string Seconds(int offset) => Start.AddSeconds(offset).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Assert.False(f.Confirm(Launch(f.Key, date: Seconds(-1))));
        Assert.False(f.Confirm(Launch(f.Key, date: Seconds(1))));
        f.Time.Now = Start + Age;
        Assert.False(f.Confirm(Launch(f.Key)));
        Assert.True(f.Confirm(Launch(f.Key, date: Seconds(1))));
        var revoked = new Fixture(provider);
        revoked.Boundary.RevokeSession(A.SessionId);
        Assert.False(revoked.Confirm(Launch(revoked.Key)));
        var removed = new Fixture(provider);
        removed.Boundary.RevokeMembership(A.Scope);
        Assert.False(removed.Confirm(Launch(removed.Key)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AmbiguousOrAbsentFieldsDoNotConsumeAnIntent(bool telegram)
    {
        var f = new Fixture(telegram ? StandIdentityProvider.Telegram : StandIdentityProvider.Max);
        string data = Launch(f.Key);
        foreach (var malformed in new string?[] { null, "", new('a',16385), data + "&user=x",
            data + "&hash=x", data + "&x", data + "&auth_date=0", data + "&x=%", data + "&x=%EF%FF",
            data + "&x=%0A", data + "&x=%0D", data + "&x=%00", data + "&=bad", data + "&%75ser=bad",
            data.Replace("query_id=Test%3D2", "query_id=Test%253D2"), data.Replace("hash=", "hash=z"),
            data.Replace("hash=", "unsupported="), data.Replace("start_param=", "param=") })
            Assert.False(f.Confirm(malformed));
        foreach (var invalid in new[] { "", "0", "999999999999999999999", "253402300799", "-7", "123.1" })
            Assert.False(f.Confirm(Launch(f.Key, date: invalid)));
        foreach (var invalid in new string?[] { null, "null", "[]", "{", "{}", """{"id":"4500000123456"}""",
            """{"id":-1}""", """{"id":4500000123456,"is_bot":true}""", """{"id":1,"id":4500000123456}""",
            Profile.Replace("4500000123456", "4500000123457") })
            Assert.False(f.Confirm(Launch(f.Key, user: invalid)));
        Assert.True(f.Confirm(data));
    }

    [Fact]
    public void SameInstallationNumberInTwoChannelsKeepsDifferentIdentitiesAndKeys()
    {
        var f = new Fixture(StandIdentityProvider.Max);
        var telegram = Registration(StandIdentityProvider.Telegram, Installation, A.Scope.TenantId, f.OtherKey);
        var max = Registration(StandIdentityProvider.Max, Installation, A.Scope.TenantId, f.Key);
        var links = new StandChannelLinks(f.Boundary, [telegram, max]);
        Assert.False(links.Confirm(A, Intent, StandIdentityProvider.Max, Installation, Launch(f.OtherKey)));
        Assert.False(links.Confirm(A, Intent, StandIdentityProvider.Telegram, Installation, Launch(f.OtherKey)));

        // No optional signature, query or profile information required.
        var values = new SortedDictionary<string,string>(StringComparer.Ordinal)
        {
            ["auth_date"] = Start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            ["start_param"] = Intent.ToString("N"),
            ["user"] = """{"id":4500000123456}"""
        };
        var body = Encoding.UTF8.GetBytes(string.Join("\n", values.Select(x => x.Key + "=" + x.Value)));
        var key = HMACSHA256.HashData("WebAppData"u8, f.Key);
        values["hash"] = Convert.ToHexString(HMACSHA256.HashData(key, body));
        string data = string.Join("&", values.Reverse().Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value)));
        Assert.True(links.Confirm(A, Intent, StandIdentityProvider.Max, Installation, data));
        Assert.False(f.Boundary.HasConfirmedLink(A, f.Identity with { Provider = StandIdentityProvider.Telegram }));
    }

    [Fact]
    public void DuplicateRoutesAndKeyReuseAreRejected()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var f = new Fixture(StandIdentityProvider.Max);
        var telegram = Registration(StandIdentityProvider.Telegram, Installation, A.Scope.TenantId, key);
        var max = Registration(StandIdentityProvider.Max, f.OtherInstallation, B.Scope.TenantId, key);
        Assert.Throws<ArgumentException>(() => new StandChannelLinks(f.Boundary, [telegram, max]));
        var duplicate = Registration(StandIdentityProvider.Telegram, Installation, B.Scope.TenantId, f.OtherKey);
        Assert.Throws<ArgumentException>(() => new StandChannelLinks(f.Boundary, [telegram, duplicate]));
        Assert.Throws<ArgumentException>(() => Registration(StandIdentityProvider.Unknown, Installation, A.Scope.TenantId, key));
        Assert.Throws<ArgumentException>(() => new StandChannelInstallation(StandIdentityProvider.Max, Installation,
            A.Scope.TenantId, Age, key, new Dictionary<long,Guid> { [1] = Subject, [2] = Subject }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactlyOneConcurrentConfirmationSucceeds(bool telegram)
    {
        var f = new Fixture(telegram ? StandIdentityProvider.Telegram : StandIdentityProvider.Max);
        string data = Launch(f.Key);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(async _ =>
        {
            await gate.Task;
            return f.Confirm(data);
        }).ToArray();
        gate.SetResult();
        Assert.Single(await Task.WhenAll(attempts), accepted => accepted);
    }
}
