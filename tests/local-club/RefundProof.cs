using Npgsql;

internal static class RefundProof
{
    // Called after the event probe has confirmed A1 and left A2 declined and B unknown.
    internal static async Task Run(NpgsqlConnection init, NpgsqlDataSource source, Guid order, Guid payment)
    {
        static void Expect(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException($"Refund probe: {step}");
        }

        int createdCount = 0;
        async Task<string> Call(Guid request, long amount, string? outcome=null, Guid? eventId=null,
            int t=1, int v=1, string? merchant=null, Guid? transaction=null, string currency="RUB",
            string provider="tbank", bool rollback=false, bool expectDispute=false,
            Func<int,Task>? beforeCommit=null)
        {
            await using var c = await source.OpenConnectionAsync();
            await using var tx = await c.BeginTransactionAsync();
            await using var role = new NpgsqlCommand("SET LOCAL ROLE club_refund_probe",c);
            await role.ExecuteNonQueryAsync();
            await using var bind = new NpgsqlCommand("""
                SELECT set_config('club.tenant',$1,true),set_config('club.venue',$2,true)
                """,c);
            bind.Parameters.AddWithValue(t.ToString());
            bind.Parameters.AddWithValue(v.ToString());
            await bind.ExecuteNonQueryAsync();
            await using var cmd = new NpgsqlCommand(outcome is null
                ? "SELECT * FROM club.reserve_refund($1,$2,$3,$4,$5)"
                : "SELECT club.resolve_refund($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",c);
            foreach (var value in new object[] { t,v,order,request,amount }) cmd.Parameters.AddWithValue(value);
            if (outcome is not null)
                foreach (var value in new object[] { provider,"training",merchant ?? $"club-{t}-{v}",
                             transaction ?? payment,currency,eventId ?? Guid.NewGuid(),outcome })
                    cmd.Parameters.AddWithValue(value);
            string result;
            await using (var row = await cmd.ExecuteReaderAsync())
            {
                Expect(await row.ReadAsync(),"expected a result");
                result = row.GetString(0);
                if (outcome is null)
                {
                    bool created = row.GetBoolean(1);
                    bool matched = result is "confirmed" or "pending" or "declined" or "unknown";
                    Expect(matched ? row.GetBoolean(2)==expectDispute : row.IsDBNull(2),"dispute visibility");
                    Expect(!created || (result=="pending" && !expectDispute),"unexpected reservation");
                    if (created && !rollback) Interlocked.Increment(ref createdCount);
                }
                Expect(!await row.ReadAsync(),"multiple results");
            }
            if (beforeCommit is not null) await beforeCommit(c.ProcessID);
            if (rollback) await tx.RollbackAsync(); else await tx.CommitAsync();
            return result;
        }

        // Start a real retry during settlement. Observe its lock wait on this private
        // cluster before releasing the resolver, without relying on process timing.
        async Task DuringResolution(Guid request, long amount, string outcome, string resolution,
            string expected, bool dispute, bool rollback=false)
        {
            Task<string>? pending = null;
            async Task WaitForRetry(int blocker)
            {
                pending = Call(request,amount,expectDispute:dispute);
                await using var q = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database()
                                  AND $1=ANY(pg_blocking_pids(pid)))
                    """,init);
                q.Parameters.AddWithValue(blocker);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (await q.ExecuteScalarAsync() is not true)
                {
                    if (pending.IsCompleted)
                        throw new InvalidOperationException($"Refund replay escaped settlement lock: {await pending}");
                    Expect(timer.Elapsed < TimeSpan.FromSeconds(5),"retry did not wait for settlement");
                    await Task.Delay(10);
                }
            }
            string result = await Call(request,amount,outcome,rollback:rollback,beforeCommit:WaitForRetry);
            Expect(await pending! == expected && result==resolution,"replay observed incorrect settlement");
        }

        async Task Balance(long held, long returned, int parts)
        {
            await using var q = new NpgsqlCommand("""
                SELECT count(*)=3 AND bool_and(held=CASE WHEN tenant=1 AND venue=1 THEN $1 ELSE 0 END
                     AND returned=CASE WHEN tenant=1 AND venue=1 THEN $2 ELSE 0 END)
                     AND (SELECT count(*) FROM club.refund_part)=$3
                     AND (SELECT coalesce(sum(amount),0) FROM club.refund_part WHERE state IN ('pending','unknown'))=$1
                     AND (SELECT coalesce(sum(amount),0) FROM club.refund_part WHERE state='confirmed')=$2
                FROM club.payment_order
                """,init);
            q.Parameters.AddWithValue(held);
            q.Parameters.AddWithValue(returned);
            q.Parameters.AddWithValue(parts);
            Expect(await q.ExecuteScalarAsync() is true,"order and reservations disagree");
        }

        // Change just this synthetic order inside a rollback-only transaction. Both the
        // reservation and the settlement exercise the ordinary callable functions.
        async Task Drift(Guid request, string state, string change, bool checkSettlement)
        {
            await using var tx = await init.BeginTransactionAsync();
            async Task<string> Snapshot()
            {
                await using var q = new NpgsqlCommand("""
                    SELECT jsonb_build_array(
                        (SELECT jsonb_agg(o ORDER BY tenant,venue,id) FROM club.payment_order o),
                        (SELECT jsonb_agg(p ORDER BY tenant,venue,request_id) FROM club.refund_part p),
                        (SELECT jsonb_agg(e ORDER BY tenant,venue,provider,event_id) FROM club.refund_event e),
                        (SELECT jsonb_agg(i ORDER BY tenant,venue,order_id,event_id,reason) FROM club.payment_issue i)
                    )::text
                    """,init);
                return (string)(await q.ExecuteScalarAsync())!;
            }
            await using (var setup = new NpgsqlCommand("""
                SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
                """ + change,init))
                await setup.ExecuteNonQueryAsync();
            var before = await Snapshot();
            await using (var role = new NpgsqlCommand("SET LOCAL ROLE club_refund_probe",init))
                await role.ExecuteNonQueryAsync();
            await using (var replay = new NpgsqlCommand("""
                SELECT decision=$3 AND NOT created_now AND NOT disputed_now
                FROM club.reserve_refund(1,1,$1,$2,35000)
                """,init))
            {
                replay.Parameters.AddWithValue(order);
                replay.Parameters.AddWithValue(request);
                replay.Parameters.AddWithValue(state);
                Expect(await replay.ExecuteScalarAsync() is true,"preserve the recorded response");
            }
            await using (var reserve = new NpgsqlCommand("""
                SELECT decision='denied' AND NOT created_now AND disputed_now IS NULL
                FROM club.reserve_refund(1,1,$1,$2,1)
                """,init))
            {
                reserve.Parameters.AddWithValue(order);
                reserve.Parameters.AddWithValue(Guid.NewGuid());
                Expect(await reserve.ExecuteScalarAsync() is true,"new request accepted on inconsistent refund ledger");
            }
            if (checkSettlement)
            {
                await using var settle = new NpgsqlCommand("""
                    SELECT club.resolve_refund(1,1,$1,$2,35000,'tbank','training','club-1-1',$3,'RUB',$4,'confirmed')
                    """,init);
                settle.Parameters.AddWithValue(order);
                settle.Parameters.AddWithValue(request);
                settle.Parameters.AddWithValue(payment);
                settle.Parameters.AddWithValue(Guid.NewGuid());
                Expect(await settle.ExecuteScalarAsync() is "denied","settlement on inconsistent refund ledger");
            }
            await using (var reset = new NpgsqlCommand("RESET ROLE",init))
                await reset.ExecuteNonQueryAsync();
            Expect(await Snapshot()==before,"denied refund changed an order, part, event or issue");
            await tx.RollbackAsync();
        }

        var first = Guid.NewGuid();
        Expect(await Call(first,35000,t:2)=="denied","unknown payment");
        Expect(await Call(first,35000,v:2)=="denied","declined payment");
        Expect(await Call(first,0)=="denied" && await Call(first,-1)=="denied","nonpositive");
        Expect(await Call(first,long.MaxValue)=="exceeds","overflow");
        Expect(await Call(first,35000,rollback:true)=="pending","abort");
        await Balance(0,0,0);
        var retries = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Call(first,35000)));
        Expect(retries.All(x=>x=="pending") && createdCount==1,"one creation across concurrent retries");
        await Balance(35000,0,1);
        Expect(await Call(first,35001)=="reused","changed payload");
        var unknown = Guid.NewGuid();
        Expect(await Call(first,35000,"unknown",unknown)=="unknown","unknown");
        Expect(await Call(first,35000,"unknown",unknown)=="duplicate","repeat unknown");
        Expect(await Call(first,35000)=="unknown","unresolved retry");
        await Drift(first,"unknown","UPDATE club.payment_order SET held=0 WHERE tenant=1 AND venue=1",true);
        await Drift(first,"unknown","UPDATE club.refund_event SET amount=34999 WHERE outcome='unknown'",true);
        await Drift(first,"unknown","DELETE FROM club.refund_event WHERE outcome='unknown'",true);
        Expect(await Call(Guid.NewGuid(),85001)=="exceeds","reserve held on unknown");
        Expect(await Call(first,35000,"confirmed",merchant:"club-2-1")=="denied","merchant");
        Expect(await Call(first,35000,"confirmed",transaction:Guid.NewGuid())=="denied","payment");
        Expect(await Call(first,35000,"confirmed",provider:"local")=="denied","provider");
        Expect(await Call(first,35000,"confirmed",currency:"USD")=="denied","currency");
        Expect(await Call(first,34999,"confirmed")=="denied","amount");
        await Balance(35000,0,1);

        var contenders = new[] { Guid.NewGuid(),Guid.NewGuid() };
        var race = await Task.WhenAll(contenders.Select(k=>Call(k,58000)));
        Expect(race.Count(x=>x=="pending")==1 && race.Count(x=>x=="exceeds")==1,"concurrent overspend");
        var winner = contenders[Array.IndexOf(race,"pending")];
        await Balance(93000,0,2);
        var refused = Guid.NewGuid();
        Expect(await Call(winner,58000,"declined",refused)=="declined","refusal");
        Expect(await Call(winner,58000,"declined",refused)=="duplicate","release twice");
        Expect(await Call(winner,58000)=="declined","resubmit refusal");
        await Balance(35000,0,2);
        var confirmation = Guid.NewGuid();
        var answers = await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Call(first,35000,"confirmed",confirmation)));
        Expect(answers.Count(x=>x=="confirmed")==1 && answers.Count(x=>x=="duplicate")==7,"confirmation race");
        Expect(await Call(first,35000,"unknown")=="ignored","late unknown");
        await Balance(0,35000,2);
        await Drift(first,"confirmed","UPDATE club.payment_order SET returned=0 WHERE tenant=1 AND venue=1",false);
        await Drift(first,"confirmed","UPDATE club.refund_event SET provider='local' WHERE outcome='confirmed'",false);
        await Drift(first,"confirmed","DELETE FROM club.refund_event WHERE outcome='confirmed'",false);
        await Drift(first,"confirmed","UPDATE club.refund_event SET outcome='declined' WHERE outcome='confirmed'",false);
        await Drift(first,"confirmed","DELETE FROM club.refund_event WHERE outcome='declined'",false);
        Expect(await Call(first,35000,"confirmed")=="ignored","repeat confirmation on a different event");
        Console.WriteLine("Refund ledger: 8 drift cases denied, replay preserved, late and repeated evidence OK.");
        var second = Guid.NewGuid();
        Expect(await Call(second,85000)=="pending","second amount");
        Expect(await Call(second,85000,"confirmed")=="confirmed","final amount");
        Expect(await Call(second,85000)=="confirmed","completed replay");
        Expect(await Call(Guid.NewGuid(),1)=="exceeds","no capacity");
        await Balance(0,120000,3);
        Expect(await Call(second,85000,"declined")=="conflict","terminal conflict");
        Expect(await Call(first,35000,"declined",confirmation)=="conflict","event identity conflict");
        await Balance(0,120000,3);
        await using var flagged = new NpgsqlCommand("""
            SELECT disputed AND (SELECT count(*)=2 FROM club.payment_issue WHERE reason='refund_conflict')
              FROM club.payment_order WHERE tenant=1 AND venue=1
            """,init);
        Expect(await flagged.ExecuteScalarAsync() is true,"missing manual review");
        // Remove only synthetic refund observations before the separate cancellation vectors.
        await using var cleanup = new NpgsqlCommand("""
            DELETE FROM club.refund_event; DELETE FROM club.refund_part;
            DELETE FROM club.payment_issue WHERE reason='refund_conflict';
            UPDATE club.payment_order SET returned=0,disputed=false WHERE tenant=1 AND venue=1;
            """,init);
        await cleanup.ExecuteNonQueryAsync();
        var replay = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        Expect(await Call(replay,35000)=="pending","initial request");
        await DuringResolution(replay,35000,"declined","declined","pending",false,rollback:true);
        await Balance(35000,0,1);
        await DuringResolution(replay,35000,"declined","declined","declined",false);
        Expect(await Call(replay,35000)=="declined","historical refusal before conflict");
        Expect(await Call(attempt,85000)=="pending","reserved remainder");
        await DuringResolution(replay,35000,"confirmed","conflict","declined",true);
        var beforeRetries = createdCount;
        var replays = await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Call(replay,35000,expectDispute:true)));
        Expect(replays.All(x=>x=="declined"),"historical refusal alongside current dispute");
        Expect(await Call(replay,35001)=="reused","changed payload during dispute");
        Expect(await Call(replay,35000,t:2)=="denied","other club cannot read disputed payment");
        Expect(await Call(replay,35000,v:2)=="denied","other venue cannot read disputed payment");
        Expect(await Call(attempt,85000,expectDispute:true)=="pending","in-flight replay during dispute");
        Expect(await Call(Guid.NewGuid(),1)=="denied","no new reservation even with a balance");
        await Balance(85000,0,2);
        Expect(await Call(attempt,85000,"confirmed")=="confirmed","honor outstanding reservation");
        Expect(await Call(attempt,85000,expectDispute:true)=="confirmed","paid part remains disputed");
        Expect(createdCount==beforeRetries,"replay must not mark a new reservation");
        await Balance(0,85000,2);
        await cleanup.ExecuteNonQueryAsync();
        // A terminal refusal releases its reservation. A later contradictory success freezes new
        // requests for this payment, without losing the outcome of an already accepted request.
        var declined = Guid.NewGuid();
        var inFlight = Guid.NewGuid();
        Expect(await Call(declined,120000)=="pending","full before refusal");
        Expect(await Call(declined,120000,"declined")=="declined","full refusal");
        Expect(await Call(inFlight,96000)=="pending","reserve after refusal");
        var late = Guid.NewGuid();
        Expect(await Call(declined,120000,"confirmed",late)=="conflict","late success after refusal");
        Expect(await Call(declined,120000,"confirmed",late)=="duplicate","repeat late success");
        Expect(await Call(Guid.NewGuid(),1)=="denied","new part on disputed payment");
        Expect(await Call(Guid.NewGuid(),120000)=="denied","full refund on disputed payment");
        await Balance(96000,0,2);
        Expect(await Call(inFlight,96000,"confirmed")=="confirmed","resolve outstanding reservation");
        await Balance(0,96000,2);
        Expect(await Call(Guid.NewGuid(),24000)=="denied","dispute must survive settlement");
        await using var review = new NpgsqlCommand("""
            SELECT bool_and(disputed=(tenant=1 AND venue=1))
                AND (SELECT count(*)=1 FROM club.payment_issue WHERE reason='refund_conflict' AND amount=120000)
                AND (SELECT count(*)=2 AND count(DISTINCT outcome)=2 FROM club.refund_event WHERE request_id=$1)
                AND (SELECT state='declined' FROM club.refund_part WHERE request_id=$1)
            FROM club.payment_order
            """,init);
        review.Parameters.AddWithValue(declined);
        Expect(await review.ExecuteScalarAsync() is true,"lost disputed refund evidence");
        await cleanup.ExecuteNonQueryAsync();
        Console.WriteLine("Refund replay: one creation, commit/rollback lock waits, consistent history and dispute, no sibling disclosure OK.");
        Console.WriteLine("Refund parts: 35000 + 85000, competing 58000, held unknown, refusal, replay and scope OK.");
    }
}
