using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    internal sealed record Trainer(int Id, string Name, int[] Hours, bool Enabled)
    {
        internal bool Works(DateTimeOffset local)
        {
            int index = ((int)local.DayOfWeek + 6) % 7 * 2;
            return Enabled && Hours[index] <= local.Hour && local.Hour < Hours[index + 1];
        }
    }

    private static async Task<List<Trainer>> Coaches(NpgsqlConnection c, CancellationToken ct)
    {
        var coaches = new List<Trainer>();
        await using var q = Query(c,"SELECT * FROM club.coaches()");
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            coaches.Add(new(r.GetInt32(0),r.GetString(1),r.GetFieldValue<int[]>(2),r.GetBoolean(3)));
        return coaches;
    }

    private static async Task<HashSet<(DateTime,int)>> Lessons(NpgsqlConnection c,
        DateTimeOffset first, DateTimeOffset last, CancellationToken ct)
    {
        var busy = new HashSet<(DateTime,int)>();
        await using var q = Query(c,"""
            SELECT * FROM club.lesson_times($1,$2)
            UNION ALL SELECT slot,0 FROM club.held(1,1,$1,$2) WHERE coached
            """, first.UtcDateTime,last.UtcDateTime);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) busy.Add((r.GetDateTime(0),r.GetInt32(1)));
        return busy;
    }

    // Zero requests automatic selection for the generic queue or an unassigned Open Play game.
    private static async Task<int> TakeCoach(NpgsqlConnection c, int person, DateTimeOffset time, Guid? moving,
        CancellationToken ct)
    {
        await using var q = Query(c,"SELECT club.take_coach($1,$2,$3)",person,time.UtcDateTime);
        q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)moving ?? DBNull.Value);
        return await q.ExecuteScalarAsync(ct) is int id ? id : throw new ClubFailure("busy");
    }
}
