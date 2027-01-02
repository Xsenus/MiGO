using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// The controller keeps 99 distant games locked until the foreground and
// background reads have finished. Only the ordinary club_play pool reads them.
internal static class GamePagePressure
{
    internal static async Task Run(NpgsqlConnection fixture, NpgsqlConnectionStringBuilder games,
        NpgsqlConnectionStringBuilder bootstrap)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var readers = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(games.ConnectionString)
            { Pooling = true, MaxPoolSize = 4 }.ConnectionString);
        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System)).AddSingleton(new ClubStaff()).BuildServiceProvider();
        var run = Guid.NewGuid();
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var ids = await Seed(fixture, ct);
        var durations = new long[100];

        async Task Read(string actor, int index = -1)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.ContentType = "application/json";
            var input = new PlayRequest(actor, run, null, ids[0]);
            http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(input, web));
            long started = Stopwatch.GetTimestamp();
            var response = await ClubStore.Play(http, readers, run, ct);
            if (index >= 0) durations[index] = Stopwatch.GetElapsedTime(started).Ticks / 10;
            var data = JsonSerializer.SerializeToElement(((IValueHttpResult)response).Value, web);
            if (!data.TryGetProperty("board", out var board) || board.GetArrayLength() != 100 ||
                data.GetProperty("from").GetGuid() != ids[0] || data.GetProperty("next").GetGuid() != ids[100])
                throw new InvalidOperationException("Lost page or inclusive cursor during a deadline transition.");
            int i = 0;
            foreach (var row in board.EnumerateArray())
            {
                if (row.GetProperty("id").GetGuid() != ids[i] ||
                    row.GetProperty("phase").GetString() != (i == 0 ? "decision" : "open") ||
                    row.GetProperty("revision").GetInt32() != (i == 0 ? 2 : 1) ||
                    row.GetProperty("canHold").GetBoolean() != (i == 0 && actor == "admin") ||
                    row.GetProperty("count").GetInt32() != 0 || row.GetProperty("reserved").GetBoolean())
                    throw new InvalidOperationException("Wrong game, clock, admission or version on the board.");
                i++;
            }
        }

        long first;
        await using (var tx = await fixture.BeginTransactionAsync(ct))
        {
            await using var hold = new NpgsqlCommand("""
                SELECT count(*) FROM (SELECT id FROM club.game WHERE tenant=1 AND venue=1 AND id=ANY($1)
                                      ORDER BY starts,id FOR UPDATE) AS held
                """, fixture, tx);
            hold.Parameters.AddWithValue(ids[1..100]);
            if (await hold.ExecuteScalarAsync(ct) is not 99L) throw new InvalidOperationException("Expected 99 row locks.");

            // Make all three start before allowing the first transition to commit.
            await using var barrier = new NpgsqlConnection(bootstrap.ConnectionString);
            await barrier.OpenAsync(ct);
            await using (var block = await barrier.BeginTransactionAsync(ct))
            {
                await using var gate = new NpgsqlCommand("""
                    SELECT id FROM club.game WHERE tenant=1 AND venue=1 AND id=$1 FOR UPDATE
                    """, barrier, block);
                gate.Parameters.AddWithValue(ids[0]);
                if (await gate.ExecuteScalarAsync(ct) is not Guid) throw new InvalidOperationException("Missing first slot.");
                var player = Read("player");
                var admin = Read("admin");
                var worker = ClubStore.ProcessGameDeadlines(readers, ids[0], ct);
                await GameDeadlineProof.WaitForReaders(barrier, block, ct, player, admin, worker);
                long started = Stopwatch.GetTimestamp();
                await block.CommitAsync(ct);
                await Task.WhenAll(player, admin, worker);
                first = Stopwatch.GetElapsedTime(started).Ticks / 10;
                if (await worker != ids[100]) throw new InvalidOperationException("Wrong worker cursor.");
            }
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async lane =>
            {
                for (int i = lane; i < durations.Length; i += 4)
                    await Read(i % 2 == 0 ? "player" : "admin", i);
            }));
            await tx.RollbackAsync(ct);
        }
        await VerifyAndRemove(fixture, ids, ct);
        Array.Sort(durations);
        Console.WriteLine($"Open Play page: 99 locked, 3 readers after release_us={first}, 100 stable reads x4 pool " +
            $"p50/p95/p99_us={durations[49]}/{durations[94]}/{durations[98]}, 1 decision, next cursor and other sites intact.");
    }

    private static async Task<Guid[]> Seed(NpgsqlConnection fixture, CancellationToken ct)
    {
        var ids = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray();
        // One earlier slot, then up to three simultaneous games in club hours.
        var start = new DateTimeOffset(2099, 1, 4, 2, 0, 0, TimeSpan.Zero);
        var events = Enumerable.Range(0, ids.Length).Select(i =>
        {
            int hour = (i + 2) / 3;
            return new PlayEvent(new(2, 3, 0, 60, new("fifo", 10, true)), start.AddDays(hour / 12).AddHours(hour % 12))
                { RegistrationLimit = i == 0 ? DateTimeOffset.UnixEpoch : null };
        }).ToArray();
        await using var seed = new NpgsqlCommand("""
            WITH slot AS (
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
                SELECT 1,1,id,'openplay',court,false,starts,starts+interval '1 hour',0,'confirmed','unpaid',1
                FROM unnest($1::uuid[],$2::timestamptz[],$3::int[]) AS x(id,starts,court)
                RETURNING tenant,venue,id,starts,court,coach
            ), added AS (
                INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
                SELECT tenant,venue,id,starts,court,coach,1,body::jsonb
                FROM slot JOIN unnest($1::uuid[],$4::text[]) AS data(id,body) USING(id)
                RETURNING starts,id
            )
            SELECT array_agg(id ORDER BY starts,id) FROM added
            """, fixture);
        seed.Parameters.AddWithValue(ids);
        seed.Parameters.AddWithValue(events.Select(e => e.Starts.UtcDateTime).ToArray());
        seed.Parameters.AddWithValue(Enumerable.Range(0, ids.Length).Select(i => 1 + i % 3).ToArray());
        seed.Parameters.AddWithValue(events.Select(e => JsonSerializer.Serialize(e)).ToArray());
        return (Guid[])(await seed.ExecuteScalarAsync(ct))!;
    }

    private static async Task VerifyAndRemove(NpgsqlConnection fixture, Guid[] ids, CancellationToken ct)
    {
        await using var verify = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE id=$2 AND revision=2 AND roster->>'Phase'='decision')=1
               AND count(*) FILTER (WHERE id<>$2 AND revision=1 AND roster->>'Phase'='open')=100
               AND NOT EXISTS (SELECT FROM club.play_log)
               AND NOT EXISTS (SELECT FROM club.game_refund WHERE game_id=ANY($1))
               AND (SELECT count(*) FROM club.game WHERE (tenant,venue) IN ((1,2),(2,1))
                    AND revision=1 AND roster='{}'::jsonb)=2
            FROM club.game WHERE tenant=1 AND venue=1 AND id=ANY($1)
            """, fixture);
        verify.Parameters.AddWithValue(ids);
        verify.Parameters.AddWithValue(ids[0]);
        if (await verify.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Unexpected change in the page, journal, refund or another scope.");
        await using var remove = new NpgsqlCommand("""
            WITH removed AS (
                DELETE FROM club.game WHERE tenant=1 AND venue=1 AND id=ANY($1) RETURNING tenant,venue,id
            )
            DELETE FROM club.entry WHERE (tenant,venue,id) IN (SELECT * FROM removed) AND customer='openplay'
            """, fixture);
        remove.Parameters.AddWithValue(ids);
        if (await remove.ExecuteNonQueryAsync(ct) != ids.Length) throw new InvalidOperationException("Page cleanup failed.");
    }
}
