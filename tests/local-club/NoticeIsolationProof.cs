using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Only the dedicated outage fixture. Delay connection checkout for one role
// while the other role continues processing the same disposable club.
internal static class NoticeIsolationProof
{
    internal static async Task Run(NpgsqlConnection init, string dispatch, string games)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        var game = new PlayEvent(new(2, 2, 0, 60, new("fifo", 10, true)),
            new DateTimeOffset(2099, 1, 1, 9, 0, 0, TimeSpan.Zero))
        {
            RegistrationLimit = DateTimeOffset.UnixEpoch
        };
        await using (var seed = new NpgsqlCommand("""
            WITH slot AS (
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
                VALUES (1,1,gen_random_uuid(),'openplay',2,false,$1,$1+interval '1 hour',0,'confirmed','unpaid',1)
                RETURNING tenant,venue,id,starts,court,coach
            )
            INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
            SELECT tenant,venue,id,starts,court,coach,1,$2::jsonb FROM slot
            """, init))
        {
            seed.Parameters.AddWithValue(game.Starts);
            seed.Parameters.AddWithValue(JsonSerializer.Serialize(game));
            Require(await seed.ExecuteNonQueryAsync(ct) == 1);
        }

        await Exercise(blockDelivery: true);
        await Exercise(blockDelivery: false);
        Require(await Check("""
            SELECT (SELECT count(*)=1 AND bool_and(revision=2 AND roster->>'Phase'='decision') FROM club.game)
              AND (SELECT count(*)=1 FROM club.inbox WHERE tenant=1 AND kind='decision' AND recipient='admin')
              AND (SELECT count(*)=1 FROM club.inbox WHERE tenant=1 AND kind='move' AND recipient='player')
              AND (SELECT count(*)=4 AND bool_and(state='ready' AND attempts=0 AND lease IS NULL)
                   FROM club.outbox WHERE tenant=2)
              AND NOT EXISTS (SELECT FROM club.inbox WHERE tenant=2)
            """));
        Console.WriteLine("inbox independent");

        async Task Exercise(bool blockDelivery)
        {
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = new NpgsqlDataSourceBuilder(blockDelivery ? dispatch : games);
            slow.UsePhysicalConnectionInitializer(_ => throw new InvalidOperationException("Expected async opening."),
                async _ =>
                {
                    waiting.TrySetResult();
                    await allow.Task.WaitAsync(ct);
                });
            await using var held = slow.Build();
            await using var free = NpgsqlDataSource.Create(blockDelivery ? games : dispatch);
            using var worker = new ClubWorker(blockDelivery ? held : free, blockDelivery ? free : held,
                NullLogger<ClubWorker>.Instance);
            await worker.StartAsync(ct);
            try
            {
                await waiting.Task.WaitAsync(ct);
                if (blockDelivery)
                {
                    await Until("""
                        SELECT EXISTS (SELECT FROM club.game WHERE tenant=1 AND revision=2 AND roster->>'Phase'='decision')
                            AND EXISTS (SELECT FROM club.outbox WHERE tenant=1 AND kind='decision'
                                AND recipient='admin' AND state='ready' AND attempts=0)
                        """);
                    Require(!await Check("SELECT EXISTS (SELECT FROM club.inbox WHERE kind='decision')"));
                    allow.SetResult();
                    await Until("SELECT EXISTS (SELECT FROM club.inbox WHERE tenant=1 AND kind='decision')");
                }
                else
                {
                    // Enqueue after observing the blocked play connection. Only A may move forward.
                    await using var publish = new NpgsqlCommand("""
                        INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court)
                        SELECT t,1,$1,CASE t WHEN 1 THEN 'player' ELSE 'guest' END,'move',now(),1
                        FROM generate_series(1,2) t
                        """, init);
                    publish.Parameters.AddWithValue(Guid.NewGuid());
                    Require(await publish.ExecuteNonQueryAsync(ct) == 2);
                    await Until("SELECT EXISTS (SELECT FROM club.inbox WHERE tenant=1 AND kind='move')");
                }
                Require(worker.ExecuteTask is { IsCompleted: false });
            }
            finally
            {
                allow.TrySetResult();
                await worker.StopAsync(ct);
            }
        }

        async Task<bool> Check(string sql)
        {
            await using var q = new NpgsqlCommand(sql, init);
            return await q.ExecuteScalarAsync(ct) is true;
        }

        async Task Until(string sql)
        {
            while (!await Check(sql)) await Task.Delay(25, ct);
        }

        static void Require(bool ok)
        {
            if (!ok) throw new InvalidOperationException("Partial worker outage did not preserve the queue.");
        }
    }
}
