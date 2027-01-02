namespace MiGO.Api.Modules.Booking;

// Projection of an eligible game only. A slot never grants permission to confirm or reserve it.
internal sealed class ServiceSlot
{
    internal string Zone { get; }
    internal DateTimeOffset Start { get; }
    internal DateTimeOffset End { get; }

    private ServiceSlot(string zone, DateTimeOffset start, DateTimeOffset end) =>
        (Zone, Start, End) = (zone, start, end);

    // Wall time and explicit offset are both required. Comparing only the instant would accept a
    // nonexistent local hour normalized through an incorrect offset, or select the wrong occurrence.
    internal bool Matches(DateTime local, TimeSpan? offset) =>
        local.Kind == DateTimeKind.Unspecified && local == Start.DateTime && offset == Start.Offset;

    internal static ServiceSlot? Project(BookingWindow game, string zone, int startSeconds, int endSeconds)
    {
        if (!game.Valid || game.ExpectedPublication is null || string.IsNullOrWhiteSpace(zone) ||
            !Supported(startSeconds) || !Supported(endSeconds))
            return null;
        try
        {
            return new(zone, game.Start.ToOffset(TimeSpan.FromSeconds(startSeconds)),
                game.End.ToOffset(TimeSpan.FromSeconds(endSeconds)));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // A valid instant can project beyond the limits of DateTimeOffset.
        }
    }

    private static bool Supported(int seconds) => seconds is >= -50400 and <= 50400 && seconds % 60 == 0;
}
