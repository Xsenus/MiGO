using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static async Task CheckWindowCursorAsync(PostgresVenueBookingRead read, VerifiedVenueCalendarContext b,
        ScheduleWindow window, CancellationToken ct)
    {
        // При неизменных данных обе выдачи имеют один и тот же якорь.
        var list = await read.ReadListAsync(b, A1, 1, null, null, ct);
        var first = await read.ReadWindowAsync(b, A1, window, 1, null, null, ct);
        var cursor = first.Next ?? throw new ProofFailure("В окне B1 нет продолжения.");
        Require(list is { Status: ScopedReadStatus.Found, Rows: [var row], Next: not null } &&
                first is { Status: ScopedReadStatus.Found, Rows: [var anchor] } && row == anchor &&
                Denied(await read.ReadWindowAsync(b, A1, window, 1, null, list.Next, ct)) &&
                Denied(await read.ReadListAsync(b, A1, 1, null, cursor, ct)),
            "Нельзя переносить курсор между полным списком и окном.");
        foreach (var changed in new[] { window with { Start = window.Start.AddMinutes(1) },
                                        window with { End = window.End.AddMinutes(-1) } })
            Require(Denied(await read.ReadWindowAsync(b, A1, changed, 1, null, cursor, ct)),
                "Изменение любой границы окна должно отклонять прежнее продолжение.");
        Require(Denied(await read.ReadWindowAsync(b, A2, window, 1, null, null, ct)) &&
                Denied(await read.ReadWindowAsync(Scope(B, OldSession), A1, window, 1, null, null, ct)) &&
                Denied(await read.ReadWindowAsync(b with { RegisteredPublicId = "fixture-a" }, A1, window, 1, null, null, ct)),
            "Окно календаря требует назначения на площадку, сессии и маршрута одного клуба.");
    }

    private static async Task CheckWindowEdgesAsync(PostgresVenueBookingRead read, VerifiedVenueCalendarContext b,
        DateTimeOffset start, Guid earlier, Guid later, Guid last, CancellationToken ct)
    {
        var gap = new ScheduleWindow(start.AddHours(1), start.AddHours(2));
        Require(await read.ReadWindowAsync(b, A1, gap, 2, null, null, ct) is
                { Status: ScopedReadStatus.Found, Rows.Count: 0, Next: null },
            "Окно [15:00,16:00) не пересекает брони, заканчивающиеся в 15:00 или начинающиеся в 16:00.");

        var left = new BookingReadRow(earlier, new(start.AddHours(2), start.AddHours(3)), ReadBookingState.Held);
        var right = new BookingReadRow(later, new(start.AddHours(3), start.AddHours(4)), ReadBookingState.Held);
        var crossing = new ScheduleWindow(left.Window.Start.AddMinutes(30), right.Window.Start.AddMinutes(30));
        var first = await read.ReadWindowAsync(b, A1, crossing, 2, null, null, ct);
        var offset = TimeSpan.FromHours(3);
        var same = new ScheduleWindow(crossing.Start.ToOffset(offset), crossing.End.ToOffset(offset));
        Require(first is { Status: ScopedReadStatus.Found, Rows: [var one, var two], Next: { } next } &&
                one == left && two == right &&
                await read.ReadWindowAsync(b, A1, same, 2, null, next, ct) is
                    { Status: ScopedReadStatus.Found, Rows: [var three], Next: null } &&
                three == (right with { Id = last }),
            "Брони с обеих границ окна нужны целиком, в порядке начала и ID без потерь между страницами.");
    }
}
