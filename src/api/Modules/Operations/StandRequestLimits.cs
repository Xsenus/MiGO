namespace MiGO.Api.Modules.Operations;

internal enum StandGuardOperation { Unknown, BookingChange, TariffChange }
internal enum StandGuardResult { Unknown, Accepted, Invalid, TooLarge, RateLimited, Unavailable }

internal sealed record StandSafeFailure(int Status, string Code, string Title)
{
    // Фиксированная проекция: не принимает исключения, ID, URL, заголовки или содержимое запроса.
    internal static StandSafeFailure? For(StandGuardResult result) => result switch
    {
        StandGuardResult.Accepted => null,
        StandGuardResult.Invalid => new(400, "invalid_request", "Запрос не принят"),
        StandGuardResult.TooLarge => new(413, "request_too_large", "Запрос превышает допустимый размер"),
        StandGuardResult.RateLimited => new(429, "request_limit", "Достигнут предел запросов"),
        _ => new(503, "temporarily_unavailable", "Операция временно недоступна")
    };
}

internal sealed record StandRequestBudget(long MaxBytes, int MaxItems, int MaxAcceptedPerWindow, TimeSpan Window);

// Не middleware: один процесс, известные стендовые tenant, размеры получены от доверенного измерителя.
internal sealed class StandRequestLimits
{
    private readonly object gate = new();
    private readonly HashSet<Guid> tenants;
    private readonly TimeProvider clock;
    private readonly StandRequestBudget budget;
    private readonly Dictionary<(Guid Tenant, StandGuardOperation Operation), Bucket> counters = [];
    private readonly record struct Bucket(long Start, long Last, int Accepted);

    internal StandRequestLimits(IEnumerable<Guid> tenants, TimeProvider clock, StandRequestBudget budget)
    {
        if (budget.MaxBytes <= 0 || budget.MaxItems <= 0 || budget.MaxAcceptedPerWindow <= 0 || budget.Window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(budget));

        this.tenants = tenants.ToHashSet();
        this.clock = clock;
        this.budget = budget;
    }

    internal StandGuardResult TryAdmit(Guid tenant, StandGuardOperation operation, long measuredBytes, int itemCount)
    {
        if (tenant == Guid.Empty || !tenants.Contains(tenant) ||
            operation is not (StandGuardOperation.BookingChange or StandGuardOperation.TariffChange) ||
            measuredBytes <= 0 || itemCount <= 0)
            return StandGuardResult.Invalid;
        if (measuredBytes > budget.MaxBytes || itemCount > budget.MaxItems)
            return StandGuardResult.TooLarge;

        lock (gate)
        {
            var now = clock.GetTimestamp();
            var key = (tenant, operation);
            if (!counters.TryGetValue(key, out var entry))
                entry = new(now, now, 0);
            if (now < entry.Last)
                return StandGuardResult.Unavailable;
            if (clock.GetElapsedTime(entry.Start, now) >= budget.Window)
                entry = new(now, now, 0);
            if (entry.Accepted >= budget.MaxAcceptedPerWindow)
            {
                // Наблюдённое время не может откатиться даже после отказа.
                counters[key] = entry with { Last = now };
                return StandGuardResult.RateLimited;
            }

            counters[key] = entry with { Accepted = entry.Accepted + 1, Last = now };
            return StandGuardResult.Accepted;
        }
    }
}
