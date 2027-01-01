using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Booking;

// Each absolute start includes First.Minutes and any other requested durations.
// The server must allow every duration for this service edition and pair of resources.
internal readonly record struct ServiceStartSearch(BookingSelectionRequest First, int Count, int StepMinutes,
    IReadOnlyList<int> AdditionalMinutes);

internal sealed class ServiceStarts
{
    private const int MaxGames = 96;
    private readonly BookingWindow[] games;
    private readonly BookingSelectionRequest last;
    internal BookingWindow First => games[0];
    internal int Count => games.Length;
    internal BookingWindow this[int index] => games[index];

    internal Guid Tenant { get; }

    private ServiceStarts(Guid tenant, BookingWindow[] games, BookingSelectionRequest last) =>
        (Tenant, this.games, this.last) = (tenant, games, last);

    // The publication is immutable and monotone for this venue. Check even an empty answer.
    internal bool StillCurrent(BookingServiceTimes calendar, VerifiedVenueCalendarContext context) =>
        context.Session.Scope.TenantId == Tenant && calendar.Current(context, last) == games[^1];

    // Eligible slots form an ordered subset of this page. Never accept a duplicate,
    // a shifted end, or an extra start when pricing a game or comparing a draft.
    internal BookingWindow? MatchNext(ServiceSlot slot, ref int index)
    {
        while (index < Count && (games[index].Start < slot.Start ||
            games[index].Start == slot.Start && games[index].End < slot.End))
            index++;
        if (index == Count || games[index].Start != slot.Start || games[index].End != slot.End)
            return null;
        return games[index++];
    }

    internal static ServiceStarts? Create(BookingServiceTimes calendar, VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, int count, int stepMinutes) =>
        Create(calendar, context, new(request, count, stepMinutes, []));

    internal static ServiceStarts? Create(BookingServiceTimes calendar, VerifiedVenueCalendarContext context,
        ServiceStartSearch search)
    {
        var (request, count, stepMinutes, other) = search;
        if (count is < 1 or > MaxGames || stepMinutes is < 1 or > 1440 || (count - 1) * stepMinutes >= 1440 ||
            other?.Count is not int extra || extra < 0 || extra >= MaxGames / count)
            return null;

        // Snapshot the options before I/O, and put the longest game last for the upper-bound check.
        int size = 1 + extra;
        var minutes = new int[size];
        minutes[0] = request.Minutes;
        for (int i = 1; i < size; i++)
            minutes[i] = other[i - 1];
        Array.Sort(minutes);
        var choices = new BookingWindow[size];
        for (int i = 0; i < size; i++)
        {
            if (i > 0 && minutes[i] == minutes[i - 1] ||
                calendar.Current(context, request with { Minutes = minutes[i] }) is not { } choice ||
                i > 0 && choice.ExpectedPublication != choices[0].ExpectedPublication)
                return null;
            choices[i] = choice;
        }
        long step = stepMinutes * TimeSpan.TicksPerMinute;
        long span = step * (count - 1);
        var longest = choices[^1];
        if (longest.End.UtcTicks >= DateTime.MaxValue.Ticks - span)
            return null;

        // Versions are unique and contiguous within a service history. Reject the whole page
        // if its last start crossed an edition, publication or padded upper bound.
        var last = request with { Start = longest.Start.AddTicks(span), Minutes = minutes[^1] };
        if (calendar.Current(context, last) is not { } end || longest.ExpectedPublication != end.ExpectedPublication)
            return null;

        var games = new BookingWindow[count * size];
        int index = 0;
        for (int i = 0; i < count; i++)
            foreach (var choice in choices)
                games[index++] = choice with { Start = choice.Start.AddTicks(i * step), End = choice.End.AddTicks(i * step) };
        return new(context.Session.Scope.TenantId, games, last);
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
