using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

internal static class CourtDeadlineProof
{
    internal static async Task Run(NpgsqlConnection fixture, NpgsqlConnectionStringBuilder games)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        await using var readers = NpgsqlDataSource.Create(games.ConnectionString);
        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System)).AddSingleton(new ClubStaff()).BuildServiceProvider();
        var run = Guid.NewGuid();
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = Guid.NewGuid();
        var queue = new WaitingList { Offer = new(old, "player", DateTimeOffset.UnixEpoch), Waiting = ["guest"] };
        async Task<(int? Status, JsonElement Data)> Request(string actor, LineCommand? command)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.ContentType = "application/json";
            http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new LineRequest(actor, run, command), web));
            var result = await ClubStore.Lines(http, readers, run, ct);
            return (((IStatusCodeHttpResult)result).StatusCode,
                JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value, web));
        }

        // Each request crosses a new deadline. Use the database clock throughout.
        async Task<(int? Status, JsonElement Data)> AcrossDeadline(bool decline, int revision = 2)
        {
            Guid id;
            DateTimeOffset until;
            await using (var seed = new NpgsqlCommand("""
                WITH timing AS (SELECT clock_timestamp() + interval '1 second' AS cutoff)
                UPDATE club.court_line SET starts=CASE WHEN $4=2 AND expires IS NULL
                    THEN date_trunc('day',cutoff,'UTC')+interval '2 days 9 hours' ELSE starts END,
                    policy=$1::jsonb,waiting=jsonb_set($2::jsonb,'{Offer,Until}',to_jsonb(cutoff)),
                    offer_id=$3,offered_to='player',expires=cutoff
                FROM timing WHERE tenant=1 AND venue=1 AND revision=$4
                RETURNING id,expires
                """, fixture))
            {
                seed.Parameters.AddWithValue(JsonSerializer.Serialize(new OfferPolicy("fifo", 10, false)));
                seed.Parameters.AddWithValue(JsonSerializer.Serialize(queue));
                seed.Parameters.AddWithValue(old);
                seed.Parameters.AddWithValue(revision);
                await using var r = await seed.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Missing court fixture.");
                id = r.GetGuid(0);
                until = new(r.GetDateTime(1));
            }
            await using var tx = await fixture.BeginTransactionAsync(ct);
            await using (var hold = new NpgsqlCommand("LOCK TABLE club.entry IN ACCESS EXCLUSIVE MODE", fixture, tx))
                await hold.ExecuteNonQueryAsync(ct);
            var request = decline
                ? Request("player", new(Guid.NewGuid(), "decline", id, revision, null, null, null, null, null, old, null))
                : Request("guest", null);
            await GameDeadlineProof.WaitForReaders(fixture, tx, ct, request);
            // The lock proves the request has reached the schedule. Wait only for expiry,
            // never to infer that a request has started or made progress.
            await using (var wait = new NpgsqlCommand("""
                SELECT pg_sleep_until($1) WHERE clock_timestamp() < $1
                """, fixture, tx))
            {
                wait.Parameters.AddWithValue(until);
                await using var r = await wait.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Court request arrived too late.");
            }
            await tx.CommitAsync(ct);
            return await request;
        }

        var answer = await AcrossDeadline(true);
        if (answer.Status != 409 || answer.Data.GetProperty("error").GetString() != "stale")
            throw new InvalidOperationException("Expired court decline was not rejected.");
        await using var unchanged = new NpgsqlCommand("""
            SELECT count(*)=1 AND (SELECT count(*)=3 FROM club.line_log)
            FROM club.court_line WHERE tenant=1 AND venue=1 AND revision=2 AND offer_id=$1 AND offered_to='player'
            """, fixture);
        unchanged.Parameters.AddWithValue(old);
        if (await unchanged.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Expired answer changed the court queue.");
        var response = await AcrossDeadline(false);
        if (!response.Data.TryGetProperty("board", out var board))
            throw new InvalidOperationException($"Court read failed: {response.Status} {response.Data.GetProperty("error")}.");
        var row = board.EnumerateArray().Single();
        if (row.GetProperty("offer").ValueKind != JsonValueKind.Object || row.GetProperty("free").GetBoolean() ||
            row.GetProperty("waitingCount").GetInt32() != 0 || row.GetProperty("revision").GetInt32() != 3)
            throw new InvalidOperationException("Waiting guest did not receive the court on the first read.");
        var next = row.GetProperty("offer").GetProperty("id").GetGuid();
        var previous = (await Request("player", null)).Data.GetProperty("board").EnumerateArray().Single();
        if (next == old || next == Guid.Empty || previous.GetProperty("offer").ValueKind != JsonValueKind.Null ||
            previous.GetProperty("canRejoin").GetBoolean() || !previous.GetProperty("reserved").GetBoolean())
            throw new InvalidOperationException("Former invitee inherited the next court invitation.");
        await using var check = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE tenant=1 AND venue=1 AND revision=3 AND offer_id=$1 AND offered_to='guest'
                       AND waiting->'Closed'='["player"]'::jsonb AND waiting->'Waiting'='[]'::jsonb)=1
               AND count(*) FILTER (WHERE (tenant,venue)<>(1,1) AND revision=1 AND waiting='{}'::jsonb)=2
               AND count(*)=3 AND (SELECT count(*)=3 FROM club.line_log)
            FROM club.court_line
            """, fixture);
        check.Parameters.AddWithValue(next);
        if (await check.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Unexpected change to a court invitation or another scope.");
        Console.WriteLine("Court deadline: expired decline rejected, blocked read hands off once, no command, other scopes unchanged.");

        // A confirmed booking can have exactly the resource tuple projected for an offer.
        // Expiring one contribution to occupancy must never remove the other.
        var booking = Guid.NewGuid();
        await using (var add = new NpgsqlCommand("""
            INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
            SELECT tenant,venue,$1,'player',court,coach,starts,starts+interval '1 hour',0,'confirmed','unpaid',1
            FROM club.court_line WHERE tenant=1 AND venue=1 AND revision=3
            """, fixture))
        {
            add.Parameters.AddWithValue(booking);
            if (await add.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Missing occupied court.");
        }
        var blocked = (await AcrossDeadline(false, 3)).Data.GetProperty("board").EnumerateArray().Single();
        if (blocked.GetProperty("free").GetBoolean() || blocked.GetProperty("reserved").GetBoolean() ||
            !blocked.GetProperty("waiting").GetBoolean() || blocked.GetProperty("revision").GetInt32() != 4 ||
            blocked.GetProperty("offer").ValueKind != JsonValueKind.Null)
            throw new InvalidOperationException("An expired invitation released a confirmed court.");
        await using var remove = new NpgsqlCommand("""
            DELETE FROM club.entry WHERE tenant=1 AND venue=1 AND id=$1 AND status='confirmed' AND version=1
            """, fixture);
        remove.Parameters.AddWithValue(booking);
        if (await remove.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Court booking changed.");
        Console.WriteLine("Court deadline: matching confirmed booking stays busy, guest remains queued.");
    }
}
