using MiGO.Api.Modules.Access;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandIdentityBoundaryTests
{
    private static readonly DateTimeOffset T0 = new(2027, 2, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly StandAccountScope A = new(Id(1), Id(11));
    private static readonly StandAccountScope B = new(Id(2), Id(11)); // Тот же общий аккаунт, другая организация.
    private static readonly StandAccountScope Other = new(Id(1), Id(12));
    private static readonly StandSessionSelection Sa = new(Id(21), A);
    private static readonly StandSessionSelection Sb = new(Id(22), B);
    private static readonly StandSessionSelection So = new(Id(23), Other);
    private static readonly StandExternalIdentity Tg = new(StandIdentityProvider.Telegram, Id(31), Id(41));
    private static readonly StandExternalIdentity Max = Tg with { Provider = StandIdentityProvider.Max };
    private static readonly StandExternalIdentity TgOtherInstallation = Tg with { InstallationId = Id(32) };

    [Fact]
    public void SessionRequiresAFullCurrentTenantAndAccountAndNoImplicitTime()
    {
        var clock = new TestClock { UtcNow = T0.AddTicks(-1) };
        var boundary = Boundary(clock);
        Assert.False(boundary.IsSessionCurrent(Sa));
        clock.UtcNow = T0;
        Assert.True(boundary.IsSessionCurrent(Sa));
        Assert.True(boundary.IsSessionCurrent(Sb));
        Assert.False(boundary.IsSessionCurrent(default));
        Assert.False(boundary.IsSessionCurrent(Sa with { SessionId = Id(999) }));
        Assert.False(boundary.IsSessionCurrent(Sa with { Scope = B }));
        Assert.False(boundary.IsSessionCurrent(Sa with { Scope = Other }));
        clock.UtcNow = T0.AddMinutes(10).AddTicks(-1);
        Assert.True(boundary.IsSessionCurrent(Sa));
        clock.UtcNow = T0.AddMinutes(10);
        Assert.False(boundary.IsSessionCurrent(Sa));
        clock.UtcNow = T0.AddMinutes(11);
        Assert.False(boundary.IsSessionCurrent(Sa));
        clock.UtcNow = default;
        Assert.False(boundary.IsSessionCurrent(Sa));
    }

    [Fact]
    public void RevokedSessionCannotReadOrConfirmButAnotherAuthorizedSessionIsIndependent()
    {
        var initial = Intent(50, Sa, Tg);
        var notYetConfirmed = Intent(51, Sa, Max);
        var renewed = new StandSessionSelection(Id(24), A);
        var next = Intent(52, renewed, Max);
        var clock = new TestClock();
        var boundary = Boundary(clock, [initial, notYetConfirmed, next], [Session(Sa), Session(renewed)]);
        Assert.True(boundary.ConfirmLink(Sa, initial.Id, Proof(initial)));
        Assert.True(boundary.HasConfirmedLink(Sa, Tg));
        boundary.RevokeSession(Sa.SessionId);
        Assert.False(boundary.IsSessionCurrent(Sa));
        Assert.False(boundary.HasConfirmedLink(Sa, Tg));
        Assert.False(boundary.ConfirmLink(Sa, notYetConfirmed.Id, Proof(notYetConfirmed)));
        Assert.True(boundary.IsSessionCurrent(renewed));
        Assert.True(boundary.HasConfirmedLink(renewed, Tg));
        Assert.False(boundary.HasConfirmedLink(renewed, Max));
        Assert.True(boundary.ConfirmLink(renewed, next.Id, Proof(next, 62)));
    }

    [Fact]
    public void NoMembershipOrRevocationInOneClubNeverExtendsAccessOrRevokesAnIndependentClub()
    {
        var link = Intent(50, Sa, Tg);
        var pending = Intent(51, Sa, Max);
        var b = Intent(52, Sb, Max);
        var clock = new TestClock();
        var missing = Boundary(clock, [link], memberships: [B]);
        Assert.False(missing.IsSessionCurrent(Sa));
        Assert.False(missing.ConfirmLink(Sa, link.Id, Proof(link)));
        var boundary = Boundary(clock, [link, pending, b]);
        Assert.True(boundary.ConfirmLink(Sa, link.Id, Proof(link)));
        boundary.RevokeMembership(A);

        Assert.False(boundary.IsSessionCurrent(Sa));
        Assert.False(boundary.HasConfirmedLink(Sa, Tg));
        Assert.False(boundary.ConfirmLink(Sa, pending.Id, Proof(pending)));
        Assert.True(boundary.IsSessionCurrent(Sb));
        Assert.True(boundary.HasConfirmedLink(Sb, Tg)); // Уже действительная независимая membership этого же аккаунта.
        Assert.False(boundary.HasConfirmedLink(So, Tg));
        Assert.True(boundary.ConfirmLink(Sb, b.Id, Proof(b, 62)));
    }

    [Fact]
    public void SameSubjectAndEventAreIndependentAcrossProviderAndInstallation()
    {
        var first = Intent(50, Sa, Tg);
        var second = Intent(51, So, Max);
        var third = Intent(52, So, TgOtherInstallation);
        var boundary = Boundary(new(), [first, second, third]);

        Assert.True(boundary.ConfirmLink(Sa, first.Id, Proof(first)));
        Assert.False(boundary.HasConfirmedLink(Sa, Max));
        Assert.False(boundary.HasConfirmedLink(Sa, TgOtherInstallation));
        Assert.True(boundary.ConfirmLink(So, second.Id, Proof(second)));
        Assert.True(boundary.ConfirmLink(So, third.Id, Proof(third)));
        Assert.True(boundary.HasConfirmedLink(Sa, Tg));
        Assert.False(boundary.HasConfirmedLink(So, Tg));
        Assert.True(boundary.HasConfirmedLink(So, Max));
        Assert.True(boundary.HasConfirmedLink(So, TgOtherInstallation));
        Assert.False(boundary.HasConfirmedLink(Sa, Max));
    }

    [Fact]
    public void ConfirmationRequiresExactServerIntentSessionIdentityAndVerifiedEvent()
    {
        var intent = Intent(50, Sa, Tg);
        var sameScopeDifferentSession = new StandSessionSelection(Id(24), A);
        var boundary = Boundary(new(), [intent], [Session(Sa), Session(Sb), Session(So), Session(sameScopeDifferentSession)]);
        var proof = Proof(intent);
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, null));
        Assert.False(boundary.ConfirmLink(Sa, default, proof));
        Assert.False(boundary.ConfirmLink(Sa, Id(999), proof));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { EventId = Guid.Empty }));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { IntentId = Id(63) }));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { Identity = Max }));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { Identity = TgOtherInstallation }));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { Identity = Tg with { SubjectId = Id(42) } }));
        Assert.False(boundary.ConfirmLink(Sb, intent.Id, proof));
        Assert.False(boundary.ConfirmLink(So, intent.Id, proof));
        Assert.False(boundary.ConfirmLink(sameScopeDifferentSession, intent.Id, proof));
        Assert.False(boundary.HasConfirmedLink(Sa, Tg));

        Assert.True(boundary.ConfirmLink(Sa, intent.Id, proof));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { EventId = Id(62) }));
        Assert.True(boundary.HasConfirmedLink(Sa, Tg));
    }

    [Fact]
    public void MissingTimeUnknownProviderAndEmptyImmutableIdentityFailClosed()
    {
        var intent = Intent(50, Sa, Tg);
        var clock = new TestClock();
        foreach (var bad in new[]
        {
            intent with { StartsAt = default }, intent with { ExpiresAt = default },
            intent with { Identity = Tg with { Provider = StandIdentityProvider.Unknown } },
            intent with { Identity = Tg with { Provider = (StandIdentityProvider)99 } },
            intent with { Identity = Tg with { SubjectId = Guid.Empty } },
            intent with { Identity = Tg with { InstallationId = Guid.Empty } },
        })
            Assert.False(Boundary(clock, [bad]).ConfirmLink(Sa, bad.Id, Proof(bad)));

        var boundary = Boundary(clock, [intent]);
        var proof = Proof(intent);
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { OccurredAt = default }));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { ExpiresAt = default }));
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { ExpiresAt = proof.OccurredAt }));
        Assert.False(boundary.IsSessionCurrent(Sa with { Scope = new StandAccountScope(default, A.AccountId) }));
        Assert.False(Boundary(clock, sessions: [Session(Sa) with { StartsAt = default }]).IsSessionCurrent(Sa));
        Assert.False(Boundary(clock, sessions: [Session(Sa) with { ExpiresAt = default }]).IsSessionCurrent(Sa));
        Assert.False(boundary.HasConfirmedLink(Sa, Tg));
        Assert.True(boundary.ConfirmLink(Sa, intent.Id, proof));
    }

    [Fact]
    public void IntentAndVerifiedEventEachEndExclusivelyAndCannotPredateTheChallenge()
    {
        var intent = Intent(50, Sa, Tg);
        var proof = Proof(intent);
        var clock = new TestClock();
        var boundary = Boundary(clock, [intent]);
        clock.UtcNow = intent.StartsAt.AddTicks(-1);
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof));
        clock.UtcNow = proof.OccurredAt.AddTicks(-1);
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof));
        clock.UtcNow = proof.OccurredAt;
        Assert.False(boundary.ConfirmLink(Sa, intent.Id, proof with { OccurredAt = intent.StartsAt.AddTicks(-1) }));
        Assert.True(boundary.ConfirmLink(Sa, intent.Id, proof));

        foreach (var offset in new[] { -1, 0, 1 })
        {
            clock.UtcNow = proof.ExpiresAt.AddTicks(offset);
            var untilEventExpiry = Boundary(clock, [intent]);
            Assert.Equal(offset < 0, untilEventExpiry.ConfirmLink(Sa, intent.Id, proof));

            clock.UtcNow = intent.ExpiresAt.AddTicks(offset);
            var untilIntentExpiry = Boundary(clock, [intent]);
            Assert.Equal(offset < 0, untilIntentExpiry.ConfirmLink(Sa, intent.Id,
                proof with { ExpiresAt = intent.ExpiresAt.AddMinutes(1) }));
        }
        // Одноразовое свидетельство истекло, но действительная связь уже установлена.
        Assert.True(boundary.HasConfirmedLink(Sa, Tg));
    }

    [Fact]
    public void IntentCannotPredateItsStoredSessionAndRejectionDoesNotConsumeTheEvent()
    {
        var clock = new TestClock();
        var beforeSession = Intent(50, Sa, Tg) with { StartsAt = T0.AddMinutes(-2) };
        var valid = Intent(51, Sa, Tg) with { StartsAt = T0 };
        var prematureProof = Proof(beforeSession) with { OccurredAt = T0.AddMinutes(-1) };
        var boundary = Boundary(clock, [beforeSession, valid]);
        Assert.True(boundary.IsSessionCurrent(Sa));
        Assert.False(boundary.ConfirmLink(Sa, beforeSession.Id, prematureProof));
        Assert.False(boundary.ConfirmLink(Sa, beforeSession.Id, prematureProof with { OccurredAt = T0 }));
        Assert.False(boundary.HasConfirmedLink(Sa, Tg));

        // Тот же scoped event ID не сгорел на отказе; допустимы равные начала сессии, намерения и события.
        var validProof = Proof(valid) with { OccurredAt = T0 };
        Assert.Equal(prematureProof.EventId, validProof.EventId);
        Assert.True(boundary.ConfirmLink(Sa, valid.Id, validProof));
        Assert.True(boundary.HasConfirmedLink(Sa, Tg));

        clock.UtcNow = T0;
        var atStart = Boundary(clock, [valid]);
        Assert.True(atStart.ConfirmLink(Sa, valid.Id, validProof));
    }

    [Fact]
    public void OneVerifiedEventCannotCreateAnotherLinkAndTheFirstOwnerCannotBeReplaced()
    {
        var first = Intent(50, Sa, Tg);
        var otherSubject = Tg with { SubjectId = Id(42) };
        var second = Intent(51, So, otherSubject);
        var conflict = Intent(52, So, Tg);
        var boundary = Boundary(new(), [first, second, conflict]);
        Assert.True(boundary.ConfirmLink(Sa, first.Id, Proof(first)));
        Assert.False(boundary.ConfirmLink(So, second.Id, Proof(second))); // Тот же event у той же установки.
        Assert.False(boundary.HasConfirmedLink(So, otherSubject));
        Assert.False(boundary.ConfirmLink(So, conflict.Id, Proof(conflict, 62)));
        Assert.False(boundary.ConfirmLink(So, conflict.Id, Proof(conflict, 63)));
        Assert.False(boundary.HasConfirmedLink(So, Tg));
        Assert.True(boundary.HasConfirmedLink(Sa, Tg));
        Assert.True(boundary.ConfirmLink(So, second.Id, Proof(second, 64)));
    }

    [Fact]
    public async Task ConcurrentRepeatAndCompetingAccountsHaveOneWinnerEach()
    {
        var first = Intent(50, Sa, Tg);
        var boundary = Boundary(new(), [first]);
        var repeat = await Race(
            () => boundary.ConfirmLink(Sa, first.Id, Proof(first)),
            () => boundary.ConfirmLink(Sa, first.Id, Proof(first)));
        Assert.Single(repeat, result => result);
        Assert.True(boundary.HasConfirmedLink(Sa, Tg));

        var otherClubAndAccount = new StandSessionSelection(Id(24), new StandAccountScope(B.TenantId, Other.AccountId));
        var other = Intent(51, otherClubAndAccount, Tg);
        var competing = Boundary(new(), [first, other], [Session(Sa), Session(otherClubAndAccount)], [A, otherClubAndAccount.Scope]);
        var claims = await Race(
            () => competing.ConfirmLink(Sa, first.Id, Proof(first)),
            () => competing.ConfirmLink(otherClubAndAccount, other.Id, Proof(other, 62)));
        Assert.Single(claims, result => result);
        Assert.Equal(claims[0], competing.HasConfirmedLink(Sa, Tg));
        Assert.Equal(claims[1], competing.HasConfirmedLink(otherClubAndAccount, Tg));
    }

    private static async Task<bool[]> Race(params Func<bool>[] operations)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = operations.Select(async operation => { await start.Task; return operation(); }).ToArray();
        start.SetResult();
        return await Task.WhenAll(pending);
    }

    private static StandIdentityBoundary Boundary(TestClock clock, StandLinkIntent[]? intents = null,
        StandSessionFact[]? sessions = null, StandAccountScope[]? memberships = null) =>
        new(clock, sessions ?? [Session(Sa), Session(Sb), Session(So)], memberships ?? [A, B, Other], intents ?? []);

    private static StandSessionFact Session(StandSessionSelection session) => new(session, T0, T0.AddMinutes(10));
    private static StandLinkIntent Intent(int id, StandSessionSelection session, StandExternalIdentity identity) =>
        new(Id(id), session, identity, T0.AddMinutes(1), T0.AddMinutes(5));
    private static StandVerifiedLink Proof(StandLinkIntent intent, int number = 61) =>
        new(Id(number), intent.Id, intent.Identity, T0.AddMinutes(2), T0.AddMinutes(4));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = T0.AddMinutes(3);

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
