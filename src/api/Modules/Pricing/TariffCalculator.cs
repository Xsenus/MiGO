using System.Numerics;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Pricing;

internal readonly record struct TariffScope(Guid TenantId, Guid VenueId, Guid PlanId)
{
    internal bool Valid => TenantId != Guid.Empty && VenueId != Guid.Empty && PlanId != Guid.Empty;
}

internal readonly record struct HourlyRate(ScheduleWindow Window, long MinorUnitsPerHour);

internal sealed class TariffVersion
{
    internal const int MaxRates = 256;
    internal TariffScope Scope { get; }
    internal Guid Id { get; }
    internal string Currency { get; }
    internal IReadOnlyList<HourlyRate> Rates { get; }

    private TariffVersion(TariffScope scope, Guid id, string currency, HourlyRate[] rates) =>
        (Scope, Id, Currency, Rates) = (scope, id, currency, Array.AsReadOnly(rates));

    // Two servers can load independent objects. A version identifies the complete plan,
    // including the rates outside the particular interval that the customer selected.
    internal bool SameDefinition(TariffVersion? other) =>
        ReferenceEquals(this, other) || other is not null && Scope == other.Scope && Id == other.Id &&
        Currency == other.Currency && Rates.SequenceEqual(other.Rates);

    internal static TariffVersion? Create(
        TariffScope scope, Guid id, string? currency, IReadOnlyList<HourlyRate>? rates)
    {
        if (!scope.Valid || id == Guid.Empty || currency is not { Length: 3 } ||
            !currency.All(char.IsAsciiLetterUpper) || rates is not { Count: > 0 and <= MaxRates })
        {
            return null;
        }

        // Версия владеет копией правил. Не выбираем приоритет для перекрывающихся ставок.
        var ordered = rates.OrderBy(rate => rate.Window.Start).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var rate = ordered[i];
            if (!rate.Window.Valid || rate.MinorUnitsPerHour < 0 ||
                (i > 0 && ordered[i - 1].Window.End > rate.Window.Start))
            {
                return null;
            }
        }

        return new(scope, id, currency, ordered);
    }
}

internal enum TariffStatus { Unavailable, InvalidWindow, MissingRate, AmountOverflow, Priced }
internal sealed record TariffAmount(Guid VersionId, string Currency, long MinorUnits, IReadOnlyList<HourlyRate> Slices);
internal readonly record struct TariffResult(TariffStatus Status, TariffAmount? Amount = null);

internal static class TariffCalculator
{
    internal static TariffResult Calculate(
        TariffScope? authorizedScope, TariffVersion? selectedVersion, ScheduleWindow requested)
    {
        // Версию подбирает доверенный серверный вызывающий код. Нет выбора по часам процесса или по вводу клиента.
        if (authorizedScope is not { Valid: true } scope || selectedVersion is null || selectedVersion.Scope != scope)
        {
            return new(TariffStatus.Unavailable);
        }

        if (!requested.Valid)
        {
            return new(TariffStatus.InvalidWindow);
        }

        var start = requested.Start.ToUniversalTime();
        var end = requested.End.ToUniversalTime();
        var coveredThrough = start;
        var slices = new List<HourlyRate>();
        BigInteger numerator = 0;
        foreach (var rate in selectedVersion.Rates)
        {
            if (rate.Window.End <= coveredThrough)
            {
                continue;
            }

            if (rate.Window.Start > coveredThrough)
            {
                return new(TariffStatus.MissingRate); // Разрыв не становится нулевой ставкой.
            }

            var sliceEnd = rate.Window.End < end ? rate.Window.End.ToUniversalTime() : end;
            slices.Add(new(new(coveredThrough, sliceEnd), rate.MinorUnitsPerHour));
            // Общий точный числитель: ставка в младших единицах за час × длительность в тиках.
            numerator += (BigInteger)rate.MinorUnitsPerHour * (sliceEnd - coveredThrough).Ticks;
            coveredThrough = sliceEnd;
            if (coveredThrough == end)
            {
                break;
            }
        }

        if (coveredThrough != end)
        {
            return new(TariffStatus.MissingRate);
        }

        var minor = BigInteger.DivRem(numerator, TimeSpan.TicksPerHour, out var remainder);
        if (remainder * 2 >= TimeSpan.TicksPerHour)
        {
            minor++; // Неотрицательный итог: половину младшей единицы округляем вверх один раз.
        }

        if (minor > long.MaxValue)
        {
            return new(TariffStatus.AmountOverflow);
        }

        return new(TariffStatus.Priced,
            new(selectedVersion.Id, selectedVersion.Currency, (long)minor, slices.AsReadOnly()));
    }
}
