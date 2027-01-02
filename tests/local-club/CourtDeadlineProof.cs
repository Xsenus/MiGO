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

        await IndependentLines(fixture, readers, ct);
        var after = (await Request("guest", null)).Data.GetProperty("board").EnumerateArray().ToArray();
        if (after.Length != 4 || after.Count(x => x.GetProperty("reserved").GetBoolean()) != 1 ||
            after.Count(x => x.GetProperty("offer").ValueKind == JsonValueKind.Object) != 1 ||
            after.Count(x => x.GetProperty("waiting").GetBoolean()) != 2)
            throw new InvalidOperationException("The board lost an idle line or exposed an unexpected offer.");
        Console.WriteLine("Court worker: two workers, two idle locks, one FIFO offer, manual expiry, all four lines visible.");
    }

    private static async Task IndependentLines(NpgsqlConnection fixture, NpgsqlDataSource readers, CancellationToken ct)
    {
        // The existing guest is first in line on court 1. Courts 2 and 3 cannot
        // advance by themselves. A later manual invitation still has to expire.
        await using var seed = new NpgsqlCommand("""
            INSERT INTO club.court_line(tenant,venue,id,starts,court,coach,policy,waiting,revision,offer_id,offered_to,expires)
            SELECT 1,1,gen_random_uuid(),starts + x.later,x.number,false,
                   CASE WHEN x.number=2 THEN policy ELSE $1::jsonb END,
                   CASE WHEN x.number=2 THEN $2::jsonb WHEN x.number=3 THEN $3::jsonb ELSE $4::jsonb END,1,
                   CASE WHEN x.number=1 THEN $5 END,CASE WHEN x.number=1 THEN 'player' END,
                   CASE WHEN x.number=1 THEN '1970-01-01 00:00Z'::timestamptz END
            FROM club.court_line CROSS JOIN (VALUES (2,interval '0'),(3,interval '0'),(1,interval '1 hour')) x(number,later)
            WHERE tenant=1 AND venue=1 AND court=1 AND revision=4
            """, fixture);
        var expired = new Invitation(Guid.NewGuid(), "player", DateTimeOffset.UnixEpoch);
        seed.Parameters.AddWithValue(JsonSerializer.Serialize(new OfferPolicy("manual", 10, false)));
        seed.Parameters.AddWithValue(JsonSerializer.Serialize(new WaitingList()));
        seed.Parameters.AddWithValue(JsonSerializer.Serialize(new WaitingList { Waiting = ["guest"] }));
        seed.Parameters.AddWithValue(JsonSerializer.Serialize(new WaitingList { Offer = expired, Waiting = ["guest"] }));
        seed.Parameters.AddWithValue(expired.Id);
        if (await seed.ExecuteNonQueryAsync(ct) != 3) throw new InvalidOperationException("Missing idle court lines.");

        await using var tx = await fixture.BeginTransactionAsync(ct);
        await using var hold = new NpgsqlCommand("""
            SELECT starts,court FROM club.court_line WHERE tenant=1 AND venue=1 AND court IN (2,3) FOR UPDATE
            """, fixture, tx);
        var keys = new List<int>();
        await using (var rows = await hold.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                keys.AddRange(ClubStore.SlotKeys(new(rows.GetDateTime(0)), rows.GetInt32(1), false));
        if (keys.Count != 2) throw new InvalidOperationException("Expected two idle resources.");
        await using var gates = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(hashtext('club:1:1'), resource) FROM unnest($1::int[]) AS k(resource)
            """, fixture, tx);
        gates.Parameters.AddWithValue(keys.ToArray());
        await gates.ExecuteNonQueryAsync(ct);

        // Both workers must commit while the unrelated locks are still held.
        await Task.WhenAll(ClubStore.ProcessCourtDeadlines(readers, ct), ClubStore.ProcessCourtDeadlines(readers, ct));
        await using var verify = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE tenant=1 AND venue=1 AND court=1 AND revision=5 AND offered_to='guest'
                    AND expires > clock_timestamp() AND waiting->'Waiting'='[]'::jsonb)=1
               AND count(*) FILTER (WHERE tenant=1 AND venue=1 AND court=1 AND revision=2 AND offer_id IS NULL
                    AND waiting->'Waiting'='["guest"]'::jsonb AND waiting->'Closed'='["player"]'::jsonb)=1
               AND count(*) FILTER (WHERE tenant=1 AND venue=1 AND court IN (2,3) AND revision=1 AND offer_id IS NULL)=2
               AND count(*) FILTER (WHERE (tenant,venue)<>(1,1) AND revision=1 AND waiting='{}'::jsonb)=2
               AND count(*)=6 AND (SELECT count(*)=3 FROM club.line_log)
            FROM club.court_line
            """, fixture, tx);
        if (await verify.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Unexpected handoff, manual issue, command or change in another scope.");
        await tx.RollbackAsync(ct);
    }
}
