namespace MiGO.Api.Modules.Access;

internal enum StandIdentityProvider { Unknown, Telegram, Max }

internal readonly record struct StandAccountScope(Guid TenantId, Guid AccountId)
{
    internal bool Valid => TenantId != Guid.Empty && AccountId != Guid.Empty;
}

internal readonly record struct StandSessionSelection(Guid SessionId, StandAccountScope Scope);

internal readonly record struct StandExternalIdentity(StandIdentityProvider Provider, Guid InstallationId, Guid SubjectId)
{
    internal bool Valid => (Provider is StandIdentityProvider.Telegram or StandIdentityProvider.Max) &&
        InstallationId != Guid.Empty && SubjectId != Guid.Empty;
}

internal sealed record StandSessionFact(StandSessionSelection Selection, DateTimeOffset StartsAt, DateTimeOffset ExpiresAt);

internal sealed record StandLinkIntent(Guid Id, StandSessionSelection Selection, StandExternalIdentity Identity,
    DateTimeOffset StartsAt, DateTimeOffset ExpiresAt);

// Уже проверенный внутренний факт синтетического адаптера. Тип не проверяет подпись, не является DTO или токеном.
internal sealed record StandVerifiedLink(Guid EventId, Guid IntentId, StandExternalIdentity Identity,
    DateTimeOffset OccurredAt, DateTimeOffset ExpiresAt);

// Однопроцессная модель стенда: не зарегистрирована в API, не открывает сессии и не выдаёт права.
internal sealed class StandIdentityBoundary(TimeProvider clock, IEnumerable<StandSessionFact> sessions,
    IEnumerable<StandAccountScope> memberships, IEnumerable<StandLinkIntent> intents)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, StandSessionFact> currentSessions = sessions.ToDictionary(item => item.Selection.SessionId);
    private readonly HashSet<StandAccountScope> currentMemberships = memberships.ToHashSet();
    private readonly Dictionary<Guid, StandLinkIntent> pendingIntents = intents.ToDictionary(item => item.Id);
    private readonly Dictionary<StandExternalIdentity, Guid> linkedAccounts = [];
    private readonly HashSet<(StandIdentityProvider Provider, Guid Installation, Guid Event)> usedEvents = [];

    internal bool IsSessionCurrent(StandSessionSelection selection)
    {
        lock (gate)
            return CurrentSessionUnderLock(selection, clock.GetUtcNow()) is not null;
    }

    internal TimeProvider Clock => clock;

    // Only for short, synchronous stand operations. RevokeSession and RevokeMembership
    // cannot run between the final check and publication. Never wait for I/O here.
    internal bool TryUseCurrent(StandSessionSelection selection, Func<DateTimeOffset, bool> operation)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            return CurrentSessionUnderLock(selection, now) is not null && operation(now);
        }
    }

    internal void RevokeSession(Guid sessionId)
    {
        lock (gate)
            currentSessions.Remove(sessionId);
    }

    internal void RevokeMembership(StandAccountScope scope)
    {
        lock (gate)
            currentMemberships.Remove(scope);
    }

    internal bool ConfirmLink(StandSessionSelection selection, Guid intentId, StandVerifiedLink? verified)
    {
        lock (gate)
        {
            // Время и актуальность перечитываются после захвата: ожидание не продлевает срок.
            var now = clock.GetUtcNow();
            if (CurrentSessionUnderLock(selection, now) is not { } session || intentId == Guid.Empty || verified is null ||
                !pendingIntents.TryGetValue(intentId, out var intent) || intent.Selection != selection ||
                // Даже действительное сейчас намерение не может предшествовать сессии, к которой оно привязано.
                !intent.Identity.Valid || intent.StartsAt < session.StartsAt ||
                !InWindow(intent.StartsAt, intent.ExpiresAt, now) ||
                verified.EventId == Guid.Empty || verified.IntentId != intentId || verified.Identity != intent.Identity ||
                verified.OccurredAt < intent.StartsAt || !InWindow(verified.OccurredAt, verified.ExpiresAt, now))
                return false;

            var key = (verified.Identity.Provider, verified.Identity.InstallationId, verified.EventId);
            if (!usedEvents.Add(key))
                return false;

            // Одно подтверждение, один исход под тем же lock. Конфликт владельца не переоткрывает intent
            // и не заменяет существующую привязку. Неверная область не изменяет ни один факт.
            pendingIntents.Remove(intentId);
            return linkedAccounts.TryAdd(intent.Identity, selection.Scope.AccountId);
        }
    }

    internal bool HasConfirmedLink(StandSessionSelection selection, StandExternalIdentity identity)
    {
        lock (gate)
            return CurrentSessionUnderLock(selection, clock.GetUtcNow()) is not null && identity.Valid &&
                linkedAccounts.TryGetValue(identity, out var accountId) && accountId == selection.Scope.AccountId;
    }

    private StandSessionFact? CurrentSessionUnderLock(StandSessionSelection selection, DateTimeOffset now) =>
        selection.SessionId != Guid.Empty && selection.Scope.Valid && currentMemberships.Contains(selection.Scope) &&
        currentSessions.TryGetValue(selection.SessionId, out var current) && current.Selection == selection &&
        InWindow(current.StartsAt, current.ExpiresAt, now) ? current : null;

    private static bool InWindow(DateTimeOffset start, DateTimeOffset end, DateTimeOffset now) =>
        start != default && end != default && now != default && start <= now && now < end;
}
