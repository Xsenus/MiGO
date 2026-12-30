using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Only the disposable demo fixture. The D2 HTTP scenario separately covers paid seats and refunds.
internal static class GameDecisionProof
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal static async Task Run(NpgsqlConnection fixture, NpgsqlConnectionStringBuilder games)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System)).AddSingleton(new ClubStaff()).BuildServiceProvider();
        await using var players = Source("guest");
        await using var admins = Source("admin");
        NpgsqlDataSource Source(string actor) => NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(games.ConnectionString) { ApplicationName = "decision-" + actor }.ConnectionString);

        foreach (var decision in new[] { "hold", "cancel" })
        foreach (var first in new[] { "guest", "admin" })
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var ct = timeout.Token;
            var id = Guid.NewGuid();
            var run = Guid.NewGuid();
            var seat = Guid.NewGuid();
            var join = new PlayCommand(Guid.NewGuid(), "join", id, 3, null, null, null, null, null, null, null, 0, null);
            var rule = join with { Key = Guid.NewGuid(), Action = decision, Fee = null };
            await Seed(fixture, id, seat, ct);

            async Task<JsonElement> Submit(string actor)
            {
                bool signup = actor == "guest";
                var request = new PlayRequest(actor, run, signup ? join : rule);
                var http = new DefaultHttpContext { RequestServices = services };
                http.Request.ContentType = "application/json";
                http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(request, Web));
                var reply = await ClubStore.Play(http, signup ? players : admins, run, ct);
                var status = ((IStatusCodeHttpResult)reply).StatusCode ?? 200;
                var data = JsonSerializer.SerializeToElement(((IValueHttpResult)reply).Value, Web);
                if (signup)
                {
                    if (status != 409 || data.GetProperty("error").GetString() != "stale")
                        throw new InvalidOperationException("A paused registration must stay stale.");
                    return data;
                }
                if (status != 200 || data.GetProperty("key").GetGuid() != rule.Key || data.GetProperty("changed").GetGuid() != id)
                    throw new InvalidOperationException("Missing decision receipt.");
                var card = data.GetProperty("board").EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == id);
                bool held = decision == "hold";
                if (card.GetProperty("revision").GetInt32() != 4 ||
                    card.GetProperty("phase").GetString() != (held ? "running" : "cancelled") ||
                    card.GetProperty("count").GetInt32() != (held ? 1 : 0) || card.GetProperty("canHold").GetBoolean())
                    throw new InvalidOperationException("Incorrect decision or unexpected participant.");
                return card;
            }

            await using var tx = await fixture.BeginTransactionAsync(ct);
            await using (var gate = new NpgsqlCommand(
                "SELECT id FROM club.game WHERE tenant=1 AND venue=1 AND id=$1 FOR UPDATE", fixture, tx))
            {
                gate.Parameters.AddWithValue(id);
                if (!id.Equals(await gate.ExecuteScalarAsync(ct))) throw new InvalidOperationException("Missing game.");
            }
            var head = Submit(first);
            await GameDeadlineProof.WaitForReaders(fixture, tx, ct, head);
            var tail = Submit(first == "admin" ? "guest" : "admin");
            await GameDeadlineProof.WaitForReaders(fixture, tx, ct, head, tail);
            // The first command owns the tuple lock while waiting for the fixture transaction.
            // Require the second to be queued behind that specific command before opening the gate.
            await using (var order = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT FROM pg_stat_activity a JOIN pg_stat_activity b ON a.pid=ANY(pg_blocking_pids(b.pid))
                    WHERE a.datname=current_database() AND b.datname=a.datname
                      AND a.usename='club_play' AND b.usename='club_play'
                      AND a.application_name=$1 AND b.application_name=$2
                      AND pg_backend_pid()=ANY(pg_blocking_pids(a.pid)))
                """, fixture, tx))
            {
                order.Parameters.AddWithValue("decision-" + first);
                order.Parameters.AddWithValue(first == "admin" ? "decision-guest" : "decision-admin");
                if (await order.ExecuteScalarAsync(ct) is not true)
                    throw new InvalidOperationException("Game lock order was not established.");
            }
            await tx.CommitAsync(ct);
            var results = await Task.WhenAll(head, tail);
            await Submit("guest");
            if (!JsonElement.DeepEquals(results[first == "admin" ? 0 : 1], await Submit("admin")))
                throw new InvalidOperationException("Replay changed the decided game.");
            await CheckAndRemove(fixture, id, seat, rule, ct);
            Console.WriteLine($"Open Play decision {decision}, {first} first: ordered waits, stale signup, one decision and replay OK.");
        }
    }

    private static async Task Seed(NpgsqlConnection fixture, Guid id, Guid seat, CancellationToken ct)
    {
        var game = new PlayEvent(new(2, 2, 0, 60, new("fifo", 10, true)),
            new DateTimeOffset(2099, 1, 1, 9, 0, 0, TimeSpan.Zero))
        {
            Phase = "decision", RegistrationLimit = DateTimeOffset.UnixEpoch,
            Seats = [new("player", seat, 0, "confirmed")]
        };
        await using var seed = new NpgsqlCommand("""
            WITH slot AS (
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
                VALUES (1,1,$1,'openplay',2,false,$2,$2+interval '1 hour',0,'confirmed','unpaid',1)
                RETURNING tenant,venue,id,starts,court,coach
            )
            INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
            SELECT tenant,venue,id,starts,court,coach,3,$3::jsonb FROM slot
            """, fixture);
        seed.Parameters.AddWithValue(id);
        seed.Parameters.AddWithValue(game.Starts);
        seed.Parameters.AddWithValue(JsonSerializer.Serialize(game));
        if (await seed.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Missing paused game.");
    }

    private static async Task CheckAndRemove(NpgsqlConnection fixture, Guid id, Guid seat, PlayCommand rule, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand("""
            SELECT g.revision=4 AND jsonb_array_length(g.roster->'Seats')=1
               AND (g.roster#>>'{Seats,0,Id}')::uuid=$2 AND g.roster#>>'{Seats,0,Actor}'='player'
               AND g.roster#>>'{Seats,0,State}'=e.status AND e.customer='openplay'
               AND e.status=CASE WHEN $3='hold' THEN 'confirmed' ELSE 'cancelled' END
               AND e.version=CASE WHEN $3='hold' THEN 1 ELSE 2 END
               AND l.actor='admin' AND l.request_id=$4 AND l.revision=4 AND l.action=$3
               AND l.released=CASE WHEN $3='hold' THEN '{}'::uuid[] ELSE ARRAY[$2] END
               AND (SELECT count(*) FROM club.play_log)=1
               AND NOT EXISTS (SELECT FROM club.game_refund WHERE game_id=$1)
               AND (SELECT count(*) FROM club.game WHERE (tenant,venue) IN ((1,2),(2,1))
                    AND revision=1 AND roster='{}'::jsonb)=2
            FROM club.game g JOIN club.entry e USING (tenant,venue,id)
            JOIN club.play_log l ON (l.tenant,l.venue,l.game_id)=(g.tenant,g.venue,g.id)
            WHERE g.tenant=1 AND g.venue=1 AND g.id=$1
            """, fixture);
        check.Parameters.AddWithValue(id);
        check.Parameters.AddWithValue(seat);
        check.Parameters.AddWithValue(rule.Action);
        check.Parameters.AddWithValue(rule.Key);
        if (await check.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Unexpected roster, court, command, refund or neighboring game.");
        await using var remove = new NpgsqlCommand("""
            WITH command AS (
                DELETE FROM club.play_log WHERE tenant=1 AND venue=1 AND game_id=$1 RETURNING game_id
            ), game AS (
                DELETE FROM club.game WHERE tenant=1 AND venue=1 AND id IN (SELECT game_id FROM command) RETURNING id
            )
            DELETE FROM club.entry WHERE tenant=1 AND venue=1 AND id IN (SELECT id FROM game) AND customer='openplay'
            """, fixture);
        remove.Parameters.AddWithValue(id);
        if (await remove.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Decision fixture not removed.");
    }
}
