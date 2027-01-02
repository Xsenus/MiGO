using MiGO.Api.Modules.LocalClub;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class NoticeCommitProof
{
    private sealed class WarningLog<T> : ILogger<T>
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

    // Take the lock after the real claim commits. FOR UPDATE SKIP LOCKED would
    // otherwise skip this item. Both failures must be real PostgreSQL lock waits.
    private sealed class LockedFirst(NoticeQueue queue, NpgsqlConnection blocker) : INoticeDelivery
    {
        internal int DeliveryWaits, RetryWaits, Claims;
        internal NoticeLease? First;

        public async Task<List<NoticeLease>> Claim(CancellationToken ct)
        {
            var items = await queue.Claim(ct);
            Require(++Claims == 1 && items.Count == 8, "expected one full batch");
            First = items[0];
            await using var q = new NpgsqlCommand("""
                SELECT id FROM club.outbox WHERE tenant=1 AND venue=1 AND id=$1 AND lease=$2 FOR UPDATE
                """, blocker);
            q.Parameters.AddWithValue(First.Id);
            q.Parameters.AddWithValue(First.Token);
            Require(await q.ExecuteScalarAsync(ct) is Guid id && id == First.Id, "first lease not locked");
            return items;
        }

        public async Task<int> Deliver(NoticeLease item, CancellationToken ct)
        {
            try { return await queue.Deliver(item, ct); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable && item == First)
            {
                DeliveryWaits++;
                throw;
            }
        }

        public async Task<int> Fail(NoticeLease item, CancellationToken ct)
        {
            try { return await queue.Fail(item, ct); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable && item == First)
            {
                RetryWaits++;
                throw;
            }
        }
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
        var log = new WarningLog<NoticeWatch>();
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
        var finalLog = new WarningLog<NoticeWatch>();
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

        // Same eight ids in A and B. Block only A's first lease and keep the lock
        // while checking the other seven deliveries. The dispatcher has its own pool.
        await Sql("""
            INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court)
            SELECT t,1,('40000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,
                   CASE t WHEN 1 THEN 'player' ELSE 'guest' END,'book',now(),1
            FROM generate_series(1,8) n CROSS JOIN generate_series(1,2) t
            """);
        var blockedBatch = new LockedFirst(queue, init);
        var workerLog = new WarningLog<ClubWorker>();
        var signals = new ClubWorkerSignals(workerLog);
        await using (var block = await init.BeginTransactionAsync(ct))
        {
            await ClubWorker.DispatchOnceAsync(blockedBatch, signals, ct);
            Require(blockedBatch is { Claims: 1, DeliveryWaits: 1, RetryWaits: 1 } &&
                    workerLog.Lines is ["Local inbox retry status unknown. Unacknowledged leases will expire."],
                "expected delivery and retry timeouts and one warning");
            await Check("""
                SELECT count(*)=8 AND bool_and(o.attempts=1)
                    AND count(*) FILTER(WHERE o.state='leased' AND o.lease IS NOT NULL AND i.id IS NULL)=1
                    AND count(*) FILTER(WHERE o.state='done' AND o.lease IS NULL AND i.recipient='player')=7
                FROM club.outbox o LEFT JOIN club.inbox i USING(tenant,venue,id)
                WHERE o.tenant=1 AND o.venue=1
                """, "one lock stopped unrelated deliveries");
            await block.RollbackAsync(ct);
        }
        await Sql(expire);
        await ClubWorker.DispatchOnceAsync(queue, signals, ct);
        Require(workerLog.Lines.Count == 1 && blockedBatch.First is { } firstLease &&
            await queue.Deliver(firstLease,ct) == 0 && await queue.Fail(firstLease,ct) == 0,
            "stale lease changed retry");
        await Check("""
            SELECT count(*)=16
                AND count(*) FILTER(WHERE o.tenant=1 AND o.state='done' AND o.attempts=1 AND i.recipient='player')=7
                AND count(*) FILTER(WHERE o.tenant=1 AND o.state='done' AND o.attempts=2 AND i.recipient='player')=1
                AND count(*) FILTER(WHERE o.tenant=2 AND o.state='ready' AND o.attempts=0 AND i.id IS NULL)=8
                AND bool_and(o.lease IS NULL)
            FROM club.outbox o LEFT JOIN club.inbox i USING(tenant,venue,id)
            """, "unexpected retry, duplicate delivery or cross-club processing");
        await Sql("DELETE FROM club.inbox; DELETE FROM club.outbox");
        Console.WriteLine("Inbox batch: both lock timeouts, 7 delivered, 1 recovered, 8 untouched in other club OK.");

        // Legacy copies may already have the same key with the wrong body.
        // Changes here are confined to this bootstrap-only disposable fixture.
        await using (var seed = await init.BeginTransactionAsync(ct))
        {
            await Sql("""
                SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
                INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred)
                SELECT tenant,venue,actor,2,gen_random_uuid(),card_version,
                       CASE WHEN actor='owner' THEN 'failed' ELSE 'allow' END,
                       CASE WHEN actor='owner' THEN 'delivered' ELSE 'allow' END,'telegram'
                FROM club.access WHERE tenant=1 AND venue=1 AND actor IN ('player','owner','guest');
                INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court)
                SELECT 1,1,('30000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,'player','book',now(),1
                FROM generate_series(1,8) n;
                INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
                SELECT tenant,venue,id,CASE right(id::text,1) WHEN '1' THEN 'guest' WHEN '2' THEN 'absent' ELSE recipient END,
                       CASE WHEN right(id::text,1)='3' THEN 'move' ELSE kind END,
                       CASE WHEN right(id::text,1)='4' THEN starts+interval '1 hour' ELSE starts END,
                       CASE WHEN right(id::text,1)='5' THEN 2 ELSE court END,
                       CASE WHEN right(id::text,1)='6' THEN created+interval '1 second' ELSE created END,
                       CASE WHEN right(id::text,1)='7' THEN now()+interval '1 day' ELSE expires END
                FROM club.outbox WHERE tenant=1 AND venue=1;
                """);
            await seed.CommitAsync(ct);
        }
        var exact = Guid.Parse("30000000-0000-0000-0000-000000000008");
        for (int attempt=1; attempt<=4; attempt++)
        {
            var batch = await queue.Claim(ct);
            Require(batch.Count==(attempt==1 ? 8 : 7),"unexpected mismatch batch");
            foreach (var item in batch)
            {
                if (item.Id==exact)
                {
                    Require(attempt==1 && await queue.Deliver(item,ct)==0,"exact legacy replay");
                    continue;
                }
                try
                {
                    await queue.Deliver(item,ct);
                    throw new InvalidOperationException("Inconsistent legacy message acknowledged.");
                }
                catch (PostgresException ex) when (ex.SqlState=="23514" && ex.ConstraintName=="inbox_delivery_match") { }
                Require(await queue.Fail(item,ct)==1,"delivery rollback lost the lease");
            }
            await Sql("UPDATE club.outbox SET available_at=now() WHERE tenant=1 AND venue=1 AND state='ready'");
        }
        Require((await queue.Claim(ct)).Count==0 && await queue.RouteMessages(ct)==8,"mismatch retry or blocked channel batch");
        await Check("""
            SELECT count(*)=8 AND count(*) FILTER (WHERE o.state='dead' AND o.attempts=4
                AND d.channel='none' AND d.outcome='skipped')=7
                AND count(*) FILTER (WHERE o.state='done' AND o.attempts=1 AND d.channel='telegram'
                    AND d.outcome='failed' AND right(o.id::text,1)='8')=1
            FROM club.outbox o JOIN club.delivery d ON (d.tenant,d.venue,d.event_id)=(o.tenant,o.venue,o.id)
            ""","mismatches reached a channel or matching copy was lost");
        await Sql("UPDATE club.inbox SET court=3 WHERE tenant=1 AND venue=1 AND right(id::text,1)='8'");
        Require(await queue.RouteMessages(ct)==1 && await queue.RouteMessages(ct)==0,"fallback retry count");
        await Check("""
            SELECT count(*)=1 AND bool_and(channel='none' AND outcome='skipped')
            FROM club.delivery WHERE attempt=2
            ""","changed content reached the fallback channel");
        await Sql("""
            DELETE FROM club.delivery; DELETE FROM club.inbox; DELETE FROM club.outbox;
            DELETE FROM club.channel_plan WHERE tenant=1 AND venue=1 AND revision=2
            """);
        Console.WriteLine("Inbox match: 7 mismatches retired, exact replay, no primary or fallback simulation for drift OK.");
    }
}
