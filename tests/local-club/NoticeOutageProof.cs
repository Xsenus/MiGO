using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

internal static class NoticeOutageProof
{
    private sealed class Signals : ILogger<ClubWorker>
    {
        private readonly ConcurrentQueue<string> lines = new();
        internal readonly TaskCompletionSource Resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly string[] Failures =
        [
            "Local test refund confirmation deferred.",
            "Local game deadlines deferred. Reads still evaluate current time.",
            "Local club deadlines deferred. Reads still evaluate current time.",
            "Local inbox temporarily unavailable. Unacknowledged leases will expire.",
            "Test channel simulation deferred. Inbox remains independent."
        ];
        private static readonly string[] Recoveries = Enum.GetValues<ClubWork>()
            .Select(step => $"Local club worker resumed {step}.").ToArray();

        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? error, Func<T, Exception?, string> format)
        {
            Require(level == LogLevel.Warning && error is null);
            lines.Enqueue(format(state, error));
            if (lines.Count >= Failures.Length + Recoveries.Length) Resumed.TrySetResult();
        }

        internal void Check(bool online)
        {
            var recorded = lines.ToArray();
            Require(recorded.Take(5).Order().SequenceEqual(Failures.Order()));
            Require(online ? recorded.Skip(5).Order().SequenceEqual(Recoveries.Order()) : recorded.Length == 5);
        }
    }

    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Unexpected local inbox outage result.");
    }

    internal static async Task Run(NpgsqlConnection init, NpgsqlDataSource dispatch, NpgsqlDataSource games)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = limit.Token;
        async Task<DateTime> Started()
        {
            await using var q = new NpgsqlCommand("""
                SELECT pg_postmaster_start_time()
                WHERE current_setting('data_directory')=$1 AND NOT EXISTS (SELECT FROM club.installation)
                """, init);
            q.Parameters.AddWithValue(Environment.GetEnvironmentVariable("CLUB_PRIVATE_PATH")!);
            return (DateTime)(await q.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("Wrong fixture."));
        }

        var started = await Started();
        // Exactly the same keys in A and B. In A leave the second lease in flight
        // and the third one on its final attempt. Commit the first before the outage.
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,attempts)
            SELECT t,1,('50000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,
                   CASE t WHEN 1 THEN 'player' ELSE 'guest' END,'book',now(),1,
                   CASE WHEN t=1 AND n=3 THEN 3 ELSE 0 END
            FROM generate_series(1,3) n CROSS JOIN generate_series(1,2) t
            """, init))
            Require(await seed.ExecuteNonQueryAsync(ct) == 6);

        var queue = new NoticeQueue(dispatch, 1, 1);
        var leases = (await queue.Claim(ct)).OrderBy(item => item.Id).ToArray();
        Require(leases.Length == 3 && await queue.Deliver(leases[0], ct) == 1);
        await init.CloseAsync();

        var signals = new Signals();
        using var worker = new ClubWorker(dispatch, games, signals);
        await worker.StartAsync(ct);
        try
        {
            Console.WriteLine("inbox ready");
            Require(await Console.In.ReadLineAsync(ct) == "stopped");
            // Outlive a real 20-second lease while the same hosted service keeps polling.
            await Task.Delay(TimeSpan.FromSeconds(21), ct);
            Require(worker.ExecuteTask is { IsCompleted: false });
            signals.Check(online: false);
            Console.WriteLine("inbox offline");
            await signals.Resumed.Task.WaitAsync(ct);
            Require(worker.ExecuteTask is { IsCompleted: false });
        }
        finally
        {
            await worker.StopAsync(ct);
        }
        signals.Check(online: true);

        await init.OpenAsync(ct);
        Require(await Started() > started);
        foreach (var lease in leases)
            Require(await queue.Deliver(lease, ct) == 0 && await queue.Fail(lease, ct) == 0);
        await using var check = new NpgsqlCommand("""
            SELECT count(*)=6 AND bool_and(o.lease IS NULL) AND
              count(*) FILTER(WHERE o.tenant=2 AND o.attempts=0 AND o.state='ready' AND i.id IS NULL)=3 AND
              count(*) FILTER(WHERE o.tenant=1 AND o.id=$1 AND o.state='done' AND o.attempts=1 AND i.recipient='player')=1 AND
              count(*) FILTER(WHERE o.tenant=1 AND o.id=$2 AND o.state='done' AND o.attempts=2 AND i.recipient='player')=1 AND
              count(*) FILTER(WHERE o.tenant=1 AND o.id=$3 AND o.state='dead' AND o.attempts=4 AND i.id IS NULL)=1 AND
              (SELECT count(*)=2 FROM club.inbox)
            FROM club.outbox o LEFT JOIN club.inbox i USING(tenant,venue,id)
            """, init);
        foreach (var lease in leases) check.Parameters.AddWithValue(lease.Id);
        Require(await check.ExecuteScalarAsync(ct) is true);
        Console.WriteLine("inbox recovered");
    }
}
