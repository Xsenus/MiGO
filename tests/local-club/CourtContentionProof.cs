using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Only called with the existing disposable demo fixtures. The normal worker
// receives no fixture connection or elevated privileges.
internal static class CourtContentionProof
{
    internal static async Task Run(NpgsqlConnection fixture, NpgsqlConnectionStringBuilder games)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = limit.Token;
        await using var readers = NpgsqlDataSource.Create(games.ConnectionString);
        var waiting = new WaitingList { Waiting = ["player", "guest"] };
        // At each hour: court 1 + coach, court 2 with and without a coach, and
        // independent court 3. Reuse all eight IDs in another venue and club.
        await using var seed = new NpgsqlCommand("""
            WITH targets AS MATERIALIZED (
                SELECT gen_random_uuid() id, date_trunc('day',statement_timestamp(),'UTC')
                    + interval '2 days 6 hours' + h*interval '1 hour' starts, n, coached
                FROM generate_series(0,1) h
                CROSS JOIN (VALUES (1,true),(2,false),(2,true),(3,false)) p(n,coached)
            )
            INSERT INTO club.court_line(tenant,venue,id,starts,court,coach,policy,waiting,revision)
            SELECT t,v,id,starts,n,coached,$1::jsonb,$2::jsonb,1
            FROM targets CROSS JOIN (VALUES (1,1),(1,2),(2,1)) scope(t,v)
            RETURNING id,starts
            """, fixture);
        seed.Parameters.AddWithValue(JsonSerializer.Serialize(new OfferPolicy("fifo", 10, false)));
        seed.Parameters.AddWithValue(JsonSerializer.Serialize(waiting));
        var ids = new HashSet<Guid>();
        var first = DateTimeOffset.MaxValue;
        await using (var result = await seed.ExecuteReaderAsync(ct))
            while (await result.ReadAsync(ct))
            {
                ids.Add(result.GetGuid(0));
                var at = new DateTimeOffset(result.GetDateTime(1));
                if (at < first) first = at;
            }
        if (ids.Count != 8) throw new InvalidOperationException("Expected eight queues per venue.");
        var offers = new Dictionary<Guid, Guid>();

        await using (var tx = await fixture.BeginTransactionAsync(ct))
        {
            // Different kinds of contention at the two hours. An attempt to wait
            // on either one will exhaust the proof deadline instead of passing.
            await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('club:1:1'),$1)", fixture, tx);
            gate.Parameters.AddWithValue(ClubStore.SlotKeys(first, 1, false).Single());
            await gate.ExecuteNonQueryAsync(ct);
            await using var row = new NpgsqlCommand("""
                SELECT id FROM club.court_line WHERE tenant=1 AND venue=1 AND id=ANY($1)
                    AND starts=$2 AND court=1 AND coach FOR UPDATE
                """, fixture, tx);
            row.Parameters.AddWithValue(ids.ToArray());
            row.Parameters.AddWithValue(first.AddHours(1).UtcDateTime);
            if (await row.ExecuteScalarAsync(ct) is not Guid)
                throw new InvalidOperationException("Expected the second blocked queue.");

            await ClubStore.ProcessCourtDeadlines(readers, ct);
            await Verify(blocked: true, tx);
            await ClubStore.ProcessCourtDeadlines(readers, ct);
            await Verify(blocked: true, tx);
            await tx.RollbackAsync(ct);
        }

        await ClubStore.ProcessCourtDeadlines(readers, ct);
        await Verify(blocked: false);
        await Task.WhenAll(ClubStore.ProcessCourtDeadlines(readers, ct), ClubStore.ProcessCourtDeadlines(readers, ct));
        await Verify(blocked: false);
        Console.WriteLine("Court contention: 2 independent offers under resource and row locks, 6 after release, 16 foreign lines intact.");

        async Task Verify(bool blocked, NpgsqlTransaction? transaction = null)
        {
            await using var check = new NpgsqlCommand("""
                SELECT tenant,venue,id,court,coach,revision,offer_id,
                       offered_to='player' AND expires>clock_timestamp() AND expires<=starts
                         AND (waiting#>>'{Offer,Id}')::uuid=offer_id AND waiting#>>'{Offer,Actor}'='player'
                         AND waiting->'Waiting'='["guest"]'::jsonb,
                       waiting=$2::jsonb AND offer_id IS NULL
                FROM club.court_line WHERE id=ANY($1)
                """, fixture, transaction);
            check.Parameters.AddWithValue(ids.ToArray());
            check.Parameters.AddWithValue(JsonSerializer.Serialize(waiting));
            int total = 0, away = 0;
            await using var result = await check.ExecuteReaderAsync(ct);
            while (await result.ReadAsync(ct))
            {
                total++;
                bool home = result.GetInt32(0) == 1 && result.GetInt32(1) == 1;
                if (!home) away++;
                var court = result.GetInt32(3);
                bool issued = home && (court == 3 || (!blocked && (court == 1 || !result.GetBoolean(4))));
                if (!issued)
                {
                    if (result.GetInt32(5) != 1 || !result.GetBoolean(8))
                        throw new InvalidOperationException("Advanced a linked queue or crossed a venue boundary.");
                    continue;
                }
                if (result.GetInt32(5) != 2 || result.IsDBNull(6) || !result.GetBoolean(7))
                    throw new InvalidOperationException("Expected exactly one offer to the first waiting player.");
                var id = result.GetGuid(2);
                var offer = result.GetGuid(6);
                if (!offers.TryAdd(id, offer) && offers[id] != offer)
                    throw new InvalidOperationException("A repeated pass replaced an invitation.");
            }
            int expected = blocked ? 2 : 6;
            if (total != 24 || away != 16 || offers.Count != expected || offers.Values.Distinct().Count() != expected)
                throw new InvalidOperationException("Unexpected number of court invitations.");
        }
    }
}
