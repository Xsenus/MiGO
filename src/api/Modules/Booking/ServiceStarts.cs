using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Booking;

// A bounded run of absolute starts for one service edition, duration and resource pair.
// The caller chooses the sampling stride, never the preparation times or duration rules.
internal sealed class ServiceStarts
{
    private readonly BookingWindow[] games;
    internal BookingWindow First => games[0];
    internal int Count => games.Length;
    internal BookingWindow this[int index] => games[index];

    internal Guid Tenant { get; }

    private ServiceStarts(Guid tenant, BookingWindow[] games) => (Tenant, this.games) = (tenant, games);

    // Eligible slots form an ordered subset of this page. Never accept a duplicate,
    // a shifted end, or an extra start when pricing a game or comparing a draft.
    internal BookingWindow? MatchNext(ServiceSlot slot, ref int index)
    {
        while (index < Count && games[index].Start < slot.Start)
            index++;
        if (index == Count || games[index].Start != slot.Start || games[index].End != slot.End)
            return null;
        return games[index++];
    }

    internal static ServiceStarts? Create(BookingServiceTimes calendar, VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, int count, int stepMinutes)
    {
        if (count is < 1 or > 96 || stepMinutes is < 1 or > 1440 || (count - 1) * stepMinutes >= 1440 ||
            calendar.Current(context, request) is not { } first)
            return null;
        long step = stepMinutes * TimeSpan.TicksPerMinute;
        long span = step * (count - 1);
        if (first.End.UtcTicks >= DateTime.MaxValue.Ticks - span)
            return null;

        // Versions are unique and contiguous within a service history. Reject the whole page
        // if its last start crossed an edition, publication or padded upper bound.
        var last = request with { Start = first.Start.AddTicks(span) };
        if (calendar.Current(context, last) is not { } end || first.ExpectedPublication != end.ExpectedPublication)
            return null;

        var games = new BookingWindow[count];
        for (int i = 0; i < count; i++)
            games[i] = first with { Start = first.Start.AddTicks(i * step), End = first.End.AddTicks(i * step) };
        return new(context.Session.Scope.TenantId, games);
    }

    internal async ValueTask<BookingWindow[]?> EligibleAsync(Guid tenant, AvailabilityPolicy court,
        AvailabilityPolicy? coach, ICanonicalLedgerReader ledger, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (tenant != Tenant || court.VenueId != First.Venue || (coach is null) != (First.Coach is null) ||
            coach is not null && coach.VenueId != First.Venue)
            return null;
        var gate = new AvailabilityGate(ledger);
        var pads = games.Select(g => g.PaddedWindows()!.Value).ToArray();
        var available = await gate.EligibleAsync(court, new(tenant, First.Court.Id),
            pads.Select(p => p.Court.Time).ToArray(), ct);
        if (available is null)
            return null;

        if (coach is not null && First.Coach is { } trainer && available.Length > 0)
        {
            var shared = await gate.EligibleAsync(coach, new(tenant, trainer.Id),
                available.Select(i => pads[i].Coach!.Value.Time).ToArray(), ct);
            if (shared is null)
                return null;
            available = shared.Select(i => available[i]).ToArray();
        }
        return available.Select(i => games[i]).ToArray();
    }
}
