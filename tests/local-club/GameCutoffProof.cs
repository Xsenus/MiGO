using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// A pending change on one row can delay the whole board past the registration
// deadline of an unrelated game with no active invitation.
internal static class GameCutoffProof
{
    internal static async Task Run(NpgsqlConnection fixture, NpgsqlConnectionStringBuilder games)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        await using var readers = NpgsqlDataSource.Create(games.ConnectionString);
        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System)).AddSingleton(new ClubStaff()).BuildServiceProvider();
        var run = Guid.NewGuid();
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var start = new DateTimeOffset(2099, 1, 2, 7, 0, 0, TimeSpan.Zero);
        var terms = new PlayTerms(2, 2, 0, 60, new("manual", 10, true));
        var gate = new PlayEvent(terms, start) { RegistrationLimit = DateTimeOffset.UnixEpoch };
        var shortGame = new PlayEvent(terms, start.AddHours(1))
        {
            Seats = [new("player", Guid.NewGuid(), 0, "confirmed")],
            Queue = new() { Waiting = ["guest"] }
        };
        var fullGame = new PlayEvent(terms, start.AddHours(2))
        {
            Seats = [new("player", Guid.NewGuid(), 0, "confirmed"), new("guest", Guid.NewGuid(), 0, "confirmed")]
        };
        await using var seed = new NpgsqlCommand("""
            WITH slot AS (
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
                SELECT 1,1,id,'openplay',2,false,starts,starts+interval '1 hour',0,'confirmed','unpaid',1
                FROM unnest($1::uuid[],$2::timestamptz[]) AS x(id,starts)
                RETURNING tenant,venue,id,starts,court,coach
            )
            INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
            SELECT tenant,venue,id,starts,court,coach,1,body::jsonb
            FROM slot JOIN unnest($1::uuid[],$3::text[]) AS data(id,body) USING(id)
            """, fixture);
        var items = new[] { gate, shortGame, fullGame };
        seed.Parameters.AddWithValue(ids);
        seed.Parameters.AddWithValue(items.Select(item => item.Starts.UtcDateTime).ToArray());
        seed.Parameters.AddWithValue(items.Select(item => JsonSerializer.Serialize(item)).ToArray());
        if (await seed.ExecuteNonQueryAsync(ct) != 3) throw new InvalidOperationException("Missing cutoff games.");

        async Task Read(string actor)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.ContentType = "application/json";
            http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new PlayRequest(actor, run, null), web));
            var reply = await ClubStore.Play(http, readers, run, ct);
            var data = JsonSerializer.SerializeToElement(((IValueHttpResult)reply).Value, web);
            var board = data.GetProperty("board").EnumerateArray().Where(r => ids.Contains(r.GetProperty("id").GetGuid())).ToArray();
            if (board.Length != 3) throw new InvalidOperationException("Expected all cutoff games.");
            for (int i = 0; i < items.Length; i++)
            {
                var row = board.Single(r => r.GetProperty("id").GetGuid() == ids[i]);
                if (row.GetProperty("phase").GetString() != (i < 2 ? "decision" : "running") ||
                    row.GetProperty("revision").GetInt32() != 2 || row.GetProperty("count").GetInt32() != i ||
                    row.GetProperty("waitingCount").GetInt32() != 0 || row.GetProperty("reserved").GetBoolean() ||
                    row.GetProperty("canHold").GetBoolean() != (actor == "admin" && i < 2) ||
                    row.GetProperty("registered").GetBoolean() != (actor == "player" && i > 0))
                    throw new InvalidOperationException("The board missed a deadline or changed confirmed seats.");
            }
        }

        // Set one exact cutoff for the second and third games. Both requests
        // must already be waiting before that instant. No command changes them.
        await using var schedule = new NpgsqlCommand("""
            UPDATE club.game SET roster=jsonb_set(roster,'{RegistrationLimit}',
                to_jsonb(statement_timestamp()+interval '1 second'))
            WHERE tenant=1 AND venue=1 AND id=ANY($1)
            RETURNING (roster->>'RegistrationLimit')::timestamptz
            """, fixture);
        schedule.Parameters.AddWithValue(ids[1..]);
        var cutoff = (DateTime)(await schedule.ExecuteScalarAsync(ct))!;
        await using (var tx = await fixture.BeginTransactionAsync(ct))
        {
            await using var hold = new NpgsqlCommand("""
                SELECT id FROM club.game WHERE tenant=1 AND venue=1 AND id=$1 FOR UPDATE
                """, fixture, tx);
            hold.Parameters.AddWithValue(ids[0]);
            if (await hold.ExecuteScalarAsync(ct) is not Guid) throw new InvalidOperationException("Missing first game.");
            var admin = Read("admin");
            var player = Read("player");
            await GameDeadlineProof.WaitForReaders(fixture, tx, ct, admin, player);
            await using var wait = new NpgsqlCommand("SELECT pg_sleep_until($1) WHERE clock_timestamp()<$1", fixture, tx);
            wait.Parameters.AddWithValue(cutoff);
            await using (var r = await wait.ExecuteReaderAsync(ct))
                if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Readers missed the test window.");
            await tx.CommitAsync(ct);
            await Task.WhenAll(admin, player);
        }

        // A stable board still needs no row locks, including on a running game.
        await using (var tx = await fixture.BeginTransactionAsync(ct))
        {
            await using var hold = new NpgsqlCommand("""
                SELECT id FROM club.game WHERE tenant=1 AND venue=1 AND id=ANY($1) FOR UPDATE
                """, fixture, tx);
            hold.Parameters.AddWithValue(ids);
            await hold.ExecuteNonQueryAsync(ct);
            await Read("player");
            await ClubStore.ProcessGameDeadlines(readers, null, ct);
            await tx.RollbackAsync(ct);
        }
        await using var check = new NpgsqlCommand("""
            SELECT count(*)=3 AND count(DISTINCT (g.xmin::text,g.cmin::text))=1
               AND bool_and(g.revision=2 AND e.version=1 AND e.status='confirmed')
               AND NOT EXISTS (SELECT FROM club.play_log)
               AND NOT EXISTS (SELECT FROM club.game_refund WHERE game_id=ANY($1))
               AND (SELECT count(*) FROM club.game WHERE (tenant,venue) IN ((1,2),(2,1))
                    AND revision=1 AND roster='{}'::jsonb)=2
            FROM club.game g JOIN club.entry e USING(tenant,venue,id)
            WHERE g.tenant=1 AND g.venue=1 AND g.id=ANY($1)
            """, fixture);
        check.Parameters.AddWithValue(ids);
        if (await check.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Expected one transition per game and no operational side effects.");
        await using var remove = new NpgsqlCommand("""
            WITH removed AS (
                DELETE FROM club.game WHERE tenant=1 AND venue=1 AND id=ANY($1) RETURNING tenant,venue,id
            )
            DELETE FROM club.entry WHERE (tenant,venue,id) IN (SELECT * FROM removed) AND customer='openplay'
            """, fixture);
        remove.Parameters.AddWithValue(ids);
        if (await remove.ExecuteNonQueryAsync(ct) != 3) throw new InvalidOperationException("Unexpected cutoff fixture.");
        Console.WriteLine("Open Play cutoff: both boards crossed two deadlines without invitations, 3 transitions in one update, stable reads without locks.");
    }
}
