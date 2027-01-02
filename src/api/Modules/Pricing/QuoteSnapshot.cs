using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Pricing;

internal readonly record struct QuoteScope(TariffScope Tariff, Guid SubjectId)
{
    internal bool Valid => Tariff.Valid && SubjectId != Guid.Empty;
}

// Уже разрешённый сервером фиксированный вычет, а не правило выбора или расчёта скидки.
internal readonly record struct ApprovedQuoteDiscount(string Currency, long MinorUnits);

internal enum QuoteIssueStatus { Unavailable, InvalidTerms, PriceUnavailable, InvalidDiscount, Issued }
internal enum QuoteCheckStatus { Unavailable, TimeUnavailable, NotYetValid, Expired, DifferentOffer, Accepted }
internal readonly record struct QuoteIssue(QuoteIssueStatus Status, QuoteSnapshot? Snapshot = null);
internal readonly record struct QuoteClaim(Guid QuoteId, ScheduleWindow Window, string? Currency, long MinorUnits)
{
    // D5 presents a local interval. Each endpoint can have a different offset.
    internal bool MatchesDisplay(DateTimeOffset start, DateTimeOffset end) =>
        Window.Start.EqualsExact(start) && Window.End.EqualsExact(end);
}
internal readonly record struct QuoteCheck(QuoteCheckStatus Status, QuoteSnapshot? Snapshot = null);

internal sealed class QuoteSnapshot
{
    internal Guid Id { get; }
    internal QuoteScope Scope { get; }
    internal ScheduleWindow Window { get; }
    internal DateTimeOffset IssuedAt { get; }
    internal DateTimeOffset ExpiresAt { get; }
    internal TariffAmount BasePrice { get; }
    internal ApprovedQuoteDiscount? Discount { get; }
    internal string Currency => BasePrice.Currency;
    internal long MinorUnits { get; }

    private QuoteSnapshot(Guid id, QuoteScope scope, ScheduleWindow window, DateTimeOffset issuedAt,
        DateTimeOffset expiresAt, TariffAmount basePrice, ApprovedQuoteDiscount? discount)
    {
        Id = id;
        Scope = scope;
        Window = new(window.Start.ToUniversalTime(), window.End.ToUniversalTime());
        IssuedAt = issuedAt.ToUniversalTime();
        ExpiresAt = expiresAt.ToUniversalTime();
        BasePrice = basePrice;
        Discount = discount;
        MinorUnits = basePrice.MinorUnits - (discount?.MinorUnits ?? 0);
    }

    internal static QuoteIssue Issue(QuoteScope? authorizedScope, Guid serverQuoteId, TariffVersion? selectedVersion,
        ScheduleWindow window, DateTimeOffset? issuedAt, DateTimeOffset? expiresAt, ApprovedQuoteDiscount? approvedDiscount = null)
    {
        if (authorizedScope is not { Valid: true } scope || selectedVersion is null || selectedVersion.Scope != scope.Tariff)
        {
            return new(QuoteIssueStatus.Unavailable);
        }

        if (serverQuoteId == Guid.Empty || !window.Valid ||
            issuedAt is not { } issued || expiresAt is not { } expires ||
            !IsExplicitInstant(issued) || !IsExplicitInstant(expires) || issued >= expires)
        {
            return new(QuoteIssueStatus.InvalidTerms);
        }

        // Нельзя передать расчёт клиента: исходную сумму и неизменяемые срезы получаем напрямую из 104-01.
        var calculation = TariffCalculator.Calculate(scope.Tariff, selectedVersion, window);
        if (calculation is not { Status: TariffStatus.Priced, Amount: { } basePrice })
        {
            return new(QuoteIssueStatus.PriceUnavailable);
        }

        if (approvedDiscount is { } discount &&
            (!string.Equals(discount.Currency, basePrice.Currency, StringComparison.Ordinal) ||
             discount.MinorUnits < 0 || discount.MinorUnits > basePrice.MinorUnits))
        {
            return new(QuoteIssueStatus.InvalidDiscount);
        }

        // Сумма уже округлена 104-01. Целый разрешённый вычет не запускает новое округление.
        return new(QuoteIssueStatus.Issued,
            new(serverQuoteId, scope, window, issued, expires, basePrice, approvedDiscount));
    }

    internal static QuoteCheck CheckClaim(QuoteScope? authorizedScope, QuoteSnapshot? serverSnapshot,
        QuoteClaim claim, DateTimeOffset? serverNow)
    {
        // Снимок и часы поставляет доверенная серверная сторона; клиент передаёт только подтверждение увиденного.
        if (authorizedScope is not { Valid: true } scope || serverSnapshot is null ||
            serverSnapshot.Scope != scope || serverSnapshot.Id != claim.QuoteId)
        {
            return new(QuoteCheckStatus.Unavailable);
        }

        if (serverNow is not { } now || !IsExplicitInstant(now))
        {
            return new(QuoteCheckStatus.TimeUnavailable);
        }

        if (now < serverSnapshot.IssuedAt)
        {
            return new(QuoteCheckStatus.NotYetValid);
        }

        if (now >= serverSnapshot.ExpiresAt)
        {
            return new(QuoteCheckStatus.Expired);
        }

        if (claim.Window != serverSnapshot.Window ||
            !string.Equals(claim.Currency, serverSnapshot.Currency, StringComparison.Ordinal) ||
            claim.MinorUnits != serverSnapshot.MinorUnits)
        {
            return new(QuoteCheckStatus.DifferentOffer);
        }

        return new(QuoteCheckStatus.Accepted, serverSnapshot);
    }

    // Нулевой UTC-момент — sentinel отсутствующего бизнес-времени, даже с другим смещением.
    private static bool IsExplicitInstant(DateTimeOffset moment) => moment != default;
}
