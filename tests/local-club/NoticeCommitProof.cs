using MiGO.Api.Modules.LocalClub;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class NoticeCommitProof
{
    private sealed class WatchLog : ILogger<NoticeWatch>
    {
        internal List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            Require(level == LogLevel.Warning && error is null, "unexpected log severity or diagnostics");
            Lines.Add(format(state, error));
        }
    }

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Inbox commit: " + detail);
    }

    internal static async Task Run(NpgsqlConnection init, NpgsqlDataSource dispatch, string connectionString)
    {
        var queue = new NoticeQueue(dispatch,1,1);
        var ct = CancellationToken.None;

        async Task Sql(string sql)
        {
            await using var q = new NpgsqlCommand(sql,init);
            await q.ExecuteNonQueryAsync(ct);
        }

        async Task Check(string sql, string label)
        {
            await using var q = new NpgsqlCommand(sql,init);
            Require(await q.ExecuteScalarAsync(ct) is true,label);
        }

        const string expire = """
            UPDATE club.outbox SET available_at=clock_timestamp()-interval '2 hours'
            WHERE tenant=1 AND venue=1 AND state='leased'
            """;
        await Sql("""
            INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court)
            SELECT t,v,'10000000-0000-0000-0000-000000000001',recipient,'book',now(),1
            FROM (VALUES (1,1,'player'),(1,2,'player'),(2,1,'guest')) AS s(t,v,recipient);
            UPDATE club.outbox SET available_at=now()-interval '2 hours' WHERE tenant<>1 OR venue<>1
            """);
        var branchQueue = new NoticeQueue(dispatch,1,2);
        var otherQueue = new NoticeQueue(dispatch,2,1);
        var delivery = new NoticeDelays(Delivery:true,FinalLease:false);
        Require(await queue.ReadDelays(60,ct)==default && await branchQueue.ReadDelays(60,ct)==delivery &&
            await otherQueue.ReadDelays(60,ct)==delivery && await otherQueue.ReadDelays(180,ct)==default,
            "wait threshold or club scope lost");
        var log = new WatchLog();
        using var watch = new NoticeWatch(queue, 60, log);
        await watch.CheckOnce(ct);
        await Sql("UPDATE club.outbox SET available_at=now()-interval '2 hours' WHERE tenant=1 AND venue=1");
        await using (var locked = await init.BeginTransactionAsync(ct))
        {
            await Sql("SELECT id FROM club.outbox WHERE tenant=1 AND venue=1 FOR UPDATE");
            Require((await queue.Claim(ct)).Count==0 && await queue.ReadDelays(60,ct)==delivery,
                "watch missed a locked first attempt");
            await watch.CheckOnce(ct);
            Require(log.Lines.Count==0, "noise after one observation");
            await watch.CheckOnce(ct);
            await watch.CheckOnce(ct);
            Require(log.Lines is ["Local inbox work has waited at least 60 min. Check the worker."],
                "duplicate, missing or identifying queue warning");
            await locked.CommitAsync(ct);
        }
        // Lose the first three leases before delivery. Lose the fourth response after commit.
        for (int attempt=1; attempt<4; attempt++)
        {
            Require((await queue.Claim(ct)).Count==1,"lost attempt");
            Require(await queue.ReadDelays(60,ct)==default,"live lease reported overdue");
            if (attempt==1)
            {
                await watch.CheckOnce(ct);
                await watch.CheckOnce(ct);
                Require(log.Lines is [_, "Local inbox delivery delay cleared. No overdue work before the final attempt."],
                    "missing or repeated recovery");
            }
            await Sql(expire);
            Require(await queue.ReadDelays(60,ct)==delivery,"elapsed lease not observed");
        }
        var last = (await queue.Claim(ct)).Single();
        Require(await queue.ReadDelays(60,ct)==default,"live fourth lease reported overdue");
        Require(await queue.Deliver(last,ct)==1,"fourth delivery");
        await Sql(expire);
        await using var fresh = NpgsqlDataSource.Create(connectionString);
        var restart = new NoticeQueue(fresh,1,1);
        Require((await restart.Claim(ct)).Count==0,"unexpected fifth attempt");
        await Check("""
            SELECT count(*)=1 AND bool_and(o.state='done' AND o.attempts=4 AND o.lease IS NULL)
            FROM club.outbox o JOIN club.inbox i USING(tenant,venue,id)
            WHERE o.tenant=1 AND o.venue=1
            ""","delivered fourth attempt was not acknowledged after restart");
        Require(await restart.Fail(last,ct)==0 && await restart.Deliver(last,ct)==0,"late result changed done");
        await Check("""
            SELECT count(*)=2 AND bool_and(state='ready' AND attempts=0)
            FROM club.outbox WHERE tenant<>1 OR venue<>1
            ""","recovery touched another scope");

        // All three events have the same ID. Hold actual current leases on the two other sites.
        var branch = (await branchQueue.Claim(ct)).Single();
        var other = (await otherQueue.Claim(ct)).Single();
        Require(branch.Id==last.Id && other.Id==last.Id &&
            await branchQueue.Deliver(last,ct)==0 && await otherQueue.Fail(branch,ct)==0 &&
            await queue.Deliver(other,ct)==0,"accepted another site's token");

        // A real insert failure after the outbox update must roll back both changes.
        // This fixture runs only during bootstrap of the disposable demo.
        await Sql("ALTER TABLE club.inbox ADD CONSTRAINT notice_probe CHECK (venue<>2) NOT VALID");
        try
        {
            await branchQueue.Deliver(branch,ct);
            throw new InvalidOperationException("Expected an inbox insert failure.");
        }
        catch (PostgresException ex) when (ex.SqlState=="23514" && ex.ConstraintName=="notice_probe") { }
        finally { await Sql("ALTER TABLE club.inbox DROP CONSTRAINT notice_probe"); }
        await Check("""
            SELECT state='leased' AND attempts=1 AND NOT EXISTS
              (SELECT FROM club.inbox WHERE tenant=1 AND venue=2)
            FROM club.outbox WHERE tenant=1 AND venue=2
            ""","failed insert was acknowledged");
        Require(await branchQueue.Fail(branch,ct)==1 && (await branchQueue.Claim(ct)).Count==0,
            "original lease or retry delay lost");
        Require(await branchQueue.ReadDelays(60,ct)==default,"backoff reported overdue");
        await Sql("UPDATE club.outbox SET available_at=now()-interval '2 hours' WHERE tenant=1 AND venue=2");
        Require(await branchQueue.ReadDelays(60,ct)==delivery,"retry was not observed");
        var again = (await branchQueue.Claim(ct)).Single();
        Require(await branchQueue.Deliver(branch,ct)==0,"stale worker wrote after retry");
        var writes = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => branchQueue.Deliver(again,ct)));
        Require(writes.Count(n => n==1)==1 && writes.Count(n => n==0)==7,"non-unique delivery");

        // Older versions could leave an inbox row while its outbox lease was still active.
        await Sql("""
            INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
            SELECT tenant,venue,id,recipient,kind,starts,court,created,expires
            FROM club.outbox WHERE tenant=2 AND venue=1;
            UPDATE club.outbox SET available_at=now() WHERE tenant=2 AND venue=1;
            """);
        var legacy = (await otherQueue.Claim(ct)).Single();
        Require(await otherQueue.Deliver(legacy,ct)==0 && await otherQueue.Fail(other,ct)==0,"legacy duplicate");
        await Check("""
            SELECT count(*)=3 AND bool_and(o.state='done' AND o.lease IS NULL AND
                o.attempts=CASE WHEN (o.tenant,o.venue)=(1,1) THEN 4 ELSE 2 END AND
                (i.recipient,i.kind,i.starts,i.court,i.created)=(o.recipient,o.kind,o.starts,o.court,o.created))
            FROM club.outbox o JOIN club.inbox i USING(tenant,venue,id)
            ""","unexpected per-site delivery history");

        await Sql("""
            INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court,expires)
            VALUES(1,1,'player','seat_offer',now(),1,now()-interval '1 second');
            """);
        var stale = (await queue.Claim(ct)).Single();
        Require(await queue.Deliver(stale,ct)==0,"expired invitation published");
        await Check("""
            SELECT state='done' AND lease IS NULL AND NOT EXISTS
                (SELECT FROM club.inbox WHERE kind='seat_offer') FROM club.outbox WHERE kind='seat_offer'
            ""","expired invitation not retired");

        // A crash before every commit is a genuine failure. Never issue a fifth lease.
        await Sql("INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court) VALUES(1,1,'guest','pay',now(),1)");
        for (int attempt=1; attempt<=4; attempt++)
        {
            var abandoned = (await queue.Claim(ct)).Single();
            if (attempt>=3)
            {
                // Expire the lease during a real lock wait on both the failure and delivery paths.
                // The worker must check the new deadline after obtaining the lock.
                await using var tx = await init.BeginTransactionAsync(ct);
                await Sql("SELECT id FROM club.outbox WHERE kind='pay' FOR UPDATE");
                var waiting = attempt==3 ? queue.Fail(abandoned,ct) : queue.Deliver(abandoned,ct);
                await using var blocked = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT FROM pg_locks WHERE NOT granted
                        AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))
                    """,init);
                while (await blocked.ExecuteScalarAsync(ct) is not true)
                {
                    if (waiting.IsCompleted)
                        throw new InvalidOperationException($"Worker skipped the outbox lock: {await waiting}");
                    await Task.Delay(5,ct);
                }
                await Sql(expire);
                await tx.CommitAsync(ct);
                Require(await waiting==0,"worker escaped expiry while waiting");
            }
            else await Sql(expire);
            Require(await queue.Deliver(abandoned,ct)==0 && await queue.Fail(abandoned,ct)==0,
                "expired lease changed state");
        }
        // The fourth abandoned lease needs retirement, never another delivery.
        // With the row locked a live dispatcher must skip it but the watch must see it.
        var final = new NoticeDelays(Delivery:false,FinalLease:true);
        Require(await restart.ReadDelays(60,ct)==final && await restart.ReadDelays(180,ct)==default &&
            await branchQueue.ReadDelays(60,ct)==default && await otherQueue.ReadDelays(60,ct)==default,
            "final lease threshold or club scope lost");
        var finalLog = new WatchLog();
        using var finalWatch = new NoticeWatch(restart,60,finalLog);
        await using (var locked = await init.BeginTransactionAsync(ct))
        {
            await Sql("SELECT id FROM club.outbox WHERE kind='pay' FOR UPDATE");
            Require((await restart.Claim(ct)).Count==0,"locked final lease claimed");
            await finalWatch.CheckOnce(ct);
            Require(finalLog.Lines.Count==0,"noise on first overdue final lease sample");
            await finalWatch.CheckOnce(ct);
            await finalWatch.CheckOnce(ct);
            Require(finalLog.Lines is ["Local inbox final lease expired at least 60 min ago. Check the worker before manual review."],
                "duplicate, missing or identifying final lease warning");
            await locked.CommitAsync(ct);
        }
        Require((await restart.Claim(ct)).Count==0,"exhausted event reissued");
        Require(await restart.ReadDelays(60,ct)==default,"dead letter counted as pending");
        await finalWatch.CheckOnce(ct);
        await finalWatch.CheckOnce(ct);
        Require(finalLog.Lines is [_, "Local inbox final lease delay cleared. Check exhausted jobs separately."],
            "missing or repeated final lease recovery");
        await Check("""
            SELECT state='dead' AND lease IS NULL AND attempts=4 AND NOT EXISTS
                (SELECT FROM club.inbox WHERE kind='pay') FROM club.outbox WHERE kind='pay'
            ""","missing dead letter");
        await Sql("DELETE FROM club.inbox; DELETE FROM club.outbox");
        Console.WriteLine("Inbox commit: fourth delivery, restart, rollback, legacy retry, 8 workers, lock wait, expiry, delay watch, overdue final lease, dead letter and 3 scopes OK.");
    }
}
