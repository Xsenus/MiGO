using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Exercise the same Board path used by the worker and the HTTP read. No wall-clock race or retries.
internal static class GameDeadlineProof
{
    private static PlayEvent WaitingGame() => new(new(1, 1, 0, 60, new("fifo", 10, false)),
        new DateTimeOffset(2099, 1, 1, 9, 0, 0, TimeSpan.Zero))
    {
        Queue = new()
        {
            Offer = new(Guid.NewGuid(), "player", new DateTimeOffset(2099, 1, 1, 8, 0, 0, TimeSpan.Zero)),
            Waiting = ["guest"]
        }
    };

    internal static async Task Run(NpgsqlConnection fixture, NpgsqlConnectionStringBuilder games)
    {
        // Use the existing isolated RLS fixtures, before they are removed. A past open game with
        // too few players still needs a decision. The other tenant and venue must stay untouched.
        var game = new PlayEvent(new(2, 2, 0, 60, new("fifo", 10, true)),
            new DateTimeOffset(2001, 1, 1, 9, 0, 0, TimeSpan.Zero));
        await using (var seed = new NpgsqlCommand("""
            UPDATE club.game SET roster=$1::jsonb WHERE tenant=1 AND venue=1 AND revision=1
            """, fixture))
        {
            seed.Parameters.AddWithValue(JsonSerializer.Serialize(game));
            if (await seed.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Missing game fixture.");
        }

        // A second, future game has a live invitation when both workers start.
        var future = WaitingGame();
        var id = Guid.NewGuid();
        await using (var add = new NpgsqlCommand("""
            WITH slot AS (
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
                VALUES (1,1,$1,'openplay',2,false,$2,$2+interval '1 hour',0,'confirmed','unpaid',1)
                RETURNING tenant,venue,id,starts,court,coach
            )
            INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
            SELECT tenant,venue,id,starts,court,coach,1,$3::jsonb FROM slot
            """, fixture))
        {
            add.Parameters.AddWithValue(id);
            add.Parameters.AddWithValue(future.Starts);
            add.Parameters.AddWithValue(JsonSerializer.Serialize(future));
            if (await add.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Missing second game.");
        }
        await using var readers = NpgsqlDataSource.Create(games.ConnectionString);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        await using var tx = await fixture.BeginTransactionAsync(ct);
        await using (var hold = new NpgsqlCommand(
            "SELECT id FROM club.game WHERE tenant=1 AND venue=1 AND starts='2001-01-01 09:00Z' FOR UPDATE", fixture, tx))
            await hold.ExecuteNonQueryAsync(ct);
        var first = ClubStore.ProcessGameDeadlines(readers, null, ct);
        var second = ClubStore.ProcessGameDeadlines(readers, null, ct);
        await WaitForReaders(fixture, tx, ct, first, second);
        // Both readers have already probed both rows. Expire the invitation during the wait
        // on the earlier game. This update must be visible to the ordered refresh.
        await using (var expire = new NpgsqlCommand("""
            UPDATE club.game SET roster=jsonb_set(roster,'{Queue,Offer,Until}',to_jsonb(clock_timestamp()))
            WHERE tenant=1 AND venue=1 AND id=$1
            """, fixture, tx))
        {
            expire.Parameters.AddWithValue(id);
            if (await expire.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Missing live invitation.");
        }
        await tx.CommitAsync(ct);
        var pages = await Task.WhenAll(first, second);
        await using var check = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE tenant=1 AND venue=1 AND revision=2 AND roster->>'Phase'='decision')=1
               AND count(*) FILTER (WHERE (tenant,venue)<>(1,1) AND revision=1 AND roster='{}'::jsonb)=2
               AND count(*) FILTER (WHERE tenant=1 AND venue=1 AND revision=2
                    AND roster#>>'{Queue,Offer,Actor}'='guest' AND roster#>'{Queue,Closed}'='["player"]'::jsonb)=1
               AND count(*)=4 AND NOT EXISTS (SELECT FROM club.play_log)
            FROM club.game
            """, fixture);
        if (pages.Any(page => page is not null) || await check.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Deadline duplicated or another tenant's game changed.");
        Console.WriteLine("Open Play deadline: two blocked readers, one revision, decision, no command, other scopes unchanged.");
        Console.WriteLine("Open Play FIFO: second game refreshed after waiting on the first.");
        // Freshly written disposable rows only. Sharing both PostgreSQL identifiers pins these
        // changes to the same transaction and the same command within that transaction.
        await using var batch = new NpgsqlCommand("""
            SELECT count(*)=2 AND count(DISTINCT (xmin::text,cmin::text))=1
            FROM club.game WHERE tenant=1 AND venue=1 AND revision=2
            """, fixture);
        if (await batch.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Expected one UPDATE for both changed games.");
        Console.WriteLine("Open Play batch: both transitions share a single UPDATE.");
        await CheckInvitation(fixture, readers, id, ct);
        // Keep the following payment fixture restricted to its own Open Play entries.
        await using var remove = new NpgsqlCommand("""
            WITH removed AS (
                DELETE FROM club.game WHERE tenant=1 AND venue=1 AND id=$1 RETURNING tenant,venue,id
            )
            DELETE FROM club.entry WHERE (tenant,venue,id) IN (SELECT * FROM removed) AND customer='openplay'
            """, fixture);
        remove.Parameters.AddWithValue(id);
        if (await remove.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Second game not removed.");
    }

    internal static async Task WaitForReaders(NpgsqlConnection fixture, NpgsqlTransaction tx,
        CancellationToken ct, params Task[] requests)
    {
        // The second waiter can be queued behind the first one's tuple lock.
        await using var waits = new NpgsqlCommand("""
            WITH waiters AS MATERIALIZED (
                SELECT pid,pg_blocking_pids(pid) blockers FROM pg_stat_activity
                WHERE datname=current_database() AND usename='club_play'
            )
            SELECT count(*)=$1 FROM waiters w WHERE pg_backend_pid()=ANY(w.blockers)
               OR EXISTS (SELECT FROM waiters x WHERE x.pid=ANY(w.blockers)
                          AND pg_backend_pid()=ANY(x.blockers))
            """, fixture, tx);
        waits.Parameters.AddWithValue(requests.Length);
        var timer = Stopwatch.StartNew();
        while (await waits.ExecuteScalarAsync(ct) is not true)
        {
            if (requests.Any(r => r.IsCompleted) || timer.Elapsed > TimeSpan.FromSeconds(2))
                throw new InvalidOperationException($"Expected {requests.Length} blocked club_play requests.");
            await Task.Delay(10, ct);
            await using var clear = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", fixture, tx);
            await clear.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task CheckInvitation(NpgsqlConnection fixture, NpgsqlDataSource readers, Guid id, CancellationToken ct)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System)).AddSingleton(new ClubStaff()).BuildServiceProvider();
        var run = Guid.NewGuid();
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        async Task<JsonElement> Read(string actor)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.ContentType = "application/json";
            http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new PlayRequest(actor, run, null), web));
            var result = await ClubStore.Play(http, readers, run, ct);
            var data = JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value, web);
            if (!data.TryGetProperty("board", out var board) || board.GetArrayLength() != 2)
                throw new InvalidOperationException("Expected two games on the authorized board.");
            return board.EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == id);
        }

        // Hold both HTTP reads between choosing the calendar day and materializing the page.
        // Set expiry from the database clock only after observing both waiters. No timed sleep.
        var game = WaitingGame();
        var old = game.Queue.Offer!.Id;
        await using var tx = await fixture.BeginTransactionAsync(ct);
        await using (var hold = new NpgsqlCommand("LOCK TABLE club.game IN ACCESS EXCLUSIVE MODE", fixture, tx))
            await hold.ExecuteNonQueryAsync(ct);
        var first = Read("guest");
        var second = Read("guest");
        await WaitForReaders(fixture, tx, ct, first, second);
        await using (var seed = new NpgsqlCommand("""
            UPDATE club.game SET roster=jsonb_set($2::jsonb,'{Queue,Offer,Until}',to_jsonb(clock_timestamp()))
            WHERE tenant=1 AND venue=1 AND revision=2 AND id=$1
            """, fixture, tx))
        {
            seed.Parameters.AddWithValue(id);
            seed.Parameters.AddWithValue(JsonSerializer.Serialize(game));
            if (await seed.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Missing FIFO fixture.");
        }
        await tx.CommitAsync(ct);
        var boards = await Task.WhenAll(first, second);
        if (boards.Any(row => row.GetProperty("offer").ValueKind != JsonValueKind.Object))
            throw new InvalidOperationException("An expired invitation survived a blocked page read.");
        var next = boards[0].GetProperty("offer").GetProperty("id").GetGuid();
        if (next == old || next == Guid.Empty || boards.Any(row => row.GetProperty("revision").GetInt32() != 3 ||
            row.GetProperty("offer").GetProperty("id").GetGuid() != next || row.GetProperty("waitingCount").GetInt32() != 0))
            throw new InvalidOperationException("Readers returned different FIFO invitations.");
        var previous = await Read("player");
        if (previous.GetProperty("offer").ValueKind != JsonValueKind.Null || previous.GetProperty("canRejoin").GetBoolean() ||
            !previous.GetProperty("reserved").GetBoolean() || previous.GetProperty("revision").GetInt32() != 3)
            throw new InvalidOperationException("Former invitee inherited the next invitation.");
        await using var check = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE tenant=1 AND venue=1 AND revision=3
                    AND (roster#>>'{Queue,Offer,Id}')::uuid=$1 AND roster#>>'{Queue,Offer,Actor}'='guest'
                    AND roster#>'{Queue,Closed}'='["player"]'::jsonb AND roster#>'{Queue,Waiting}'='[]'::jsonb)=1
               AND count(*) FILTER (WHERE (tenant,venue)<>(1,1) AND revision=1 AND roster='{}'::jsonb)=2
               AND count(*)=4 AND NOT EXISTS (SELECT FROM club.play_log)
            FROM club.game
            """, fixture);
        check.Parameters.AddWithValue(next);
        if (await check.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Expected one persisted invitation in the original venue.");
        Console.WriteLine("Open Play FIFO: two blocked reads, one persisted invitation, former invitee excluded, other scopes unchanged.");
    }
}
