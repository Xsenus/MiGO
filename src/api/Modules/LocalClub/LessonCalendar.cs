using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    // D2 stores aligned one-hour claims. A proposed [start,end) touches every
    // such hour from the floor of start up to, but never including, end.
    private static DateTimeOffset[] LessonHours(DateTimeOffset start, int minutes)
    {
        var local = ClubRules.Local(start);
        if (minutes is < 1 or > 720 || local.Ticks % TimeSpan.TicksPerMinute != 0 ||
            local.Hour < 9 || local.Hour * 60 + local.Minute + minutes > 21 * 60)
            throw new ClubFailure("invalid");

        var first = local.AddMinutes(-local.Minute);
        int count = (local.Minute + minutes + 59) / 60;
        var hours = new DateTimeOffset[count];
        for (int i = 0; i < count; i++) hours[i] = first.AddHours(i);
        return hours;
    }

    internal sealed record LessonOptions(bool Elapsed, int[] FreeCourts, int[]? AvailableCoaches, bool HasCoach)
    {
        internal bool Available(int court) => FreeCourts.Contains(court);
        internal bool WithCoach(int court) => HasCoach && Available(court);
    }

    internal sealed class LessonCalendar(DateTimeOffset now, bool offersCoaching, List<Trainer>? coaches,
        HashSet<(DateTime Slot, int Court)> taken, HashSet<DateTime> coached,
        HashSet<(DateTime Slot, int Person)>? training)
    {
        internal DateTimeOffset First { get; } = ClubRules.Midnight(now);
        internal List<Trainer>? Coaches => coaches;
        internal bool CoachAvailable { get; } = offersCoaching && (coaches is null || coaches.Any(x => x.Enabled));

        internal LessonOptions Read(DateTimeOffset start, int minutes)
        {
            if (start < First || start >= First.AddDays(7)) throw new ClubFailure("stale");
            var hours = LessonHours(start, minutes);
            if (start <= now) return new(true, [], coaches is null ? null : [], false);

            var courts = Enumerable.Range(1, 3)
                .Where(court => hours.All(h => !taken.Contains((h.UtcDateTime, court)))).ToArray();
            if (coaches is null)
                return new(false, courts, null, CoachAvailable && !hours.Any(h => coached.Contains(h.UtcDateTime)));

            // Person zero is a generic queue hold. A named lesson blocks just its
            // trainer. Do not combine different people's consecutive shifts.
            if (!CoachAvailable || training is null || hours.Any(h => training.Contains((h.UtcDateTime, 0))))
                return new(false, courts, [], false);

            var ids = coaches.Where(person => hours.All(h => person.Works(h) &&
                !training.Contains((h.UtcDateTime, person.Id)))).Select(person => person.Id).ToArray();
            return new(false, courts, ids, ids.Length > 0);
        }
    }

    // Use the caller's bound calendar transaction. All durations share these
    // projections, with no round trip for an individual court, hour or trainer.
    internal static async Task<LessonCalendar> LoadLessons(NpgsqlConnection c, DateTimeOffset now,
        bool personal, bool offersCoaching, CancellationToken ct)
    {
        var first = ClubRules.Midnight(now);
        var last = first.AddDays(7);
        var coaches = personal ? await Coaches(c,ct) : null;
        var taken = new HashSet<(DateTime, int)>();
        var coached = new HashSet<DateTime>();
        HashSet<(DateTime,int)>? training = personal ? [] : null;

        // held() compares expiry with statement_timestamp(). Even Repeatable
        // Read alone cannot make separate statements share that instant.
        const string courts = """
            SELECT slot,court_no,coached,NULL::int
            FROM club.busy(current_setting('club.tenant')::int,current_setting('club.venue')::int,$1,$2)
            """;
        const string people = """
            UNION ALL SELECT slot,NULL,false,person FROM club.lesson_times($1,$2)
            UNION ALL SELECT slot,NULL,false,0
            FROM club.held(current_setting('club.tenant')::int,current_setting('club.venue')::int,$1,$2)
            WHERE coached
            """;
        await using (var busy = Query(c, personal ? courts + "\n" + people : courts, first.UtcDateTime, last.UtcDateTime))
        await using (var reader = await busy.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var time = reader.GetDateTime(0);
                if (reader.IsDBNull(1))
                {
                    training!.Add((time, reader.GetInt32(3)));
                    continue;
                }
                taken.Add((time, reader.GetInt32(1)));
                if (reader.GetBoolean(2)) coached.Add(time);
            }
        return new(now, offersCoaching, coaches, taken, coached, training);
    }
}
