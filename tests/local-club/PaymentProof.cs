using Npgsql;

internal static class PaymentProof
{
    private static void Require(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException($"Payment probe: {step}");
    }

    private static async Task Sql(NpgsqlConnection c, string text)
    {
        await using var q = new NpgsqlCommand(text,c);
        await q.ExecuteNonQueryAsync();
    }

    internal static async Task Run(NpgsqlConnection init, NpgsqlConnectionStringBuilder bootstrap)
    {
        // Same order, transaction, request and callback identifiers in three independent merchants.
        // Only the probe seeds pending orders. Normal loopback purchases confirm in one transaction.
        await Sql(init,"""
            INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
            SELECT tenant,venue,'30000000-0000-0000-0000-000000000001',actor,1,false,
                   '2001-01-02 09:00Z','2001-01-02 10:00Z',120000,'confirmed','unpaid',1
            FROM club.access WHERE actor='player';
            INSERT INTO club.payment_order(tenant,venue,id,kind,entry_id,item_id,customer,request_id,
                                           revision,amount,provider,provider_payment)
            SELECT tenant,venue,'40000000-0000-0000-0000-000000000001','booking',id,id,customer,
                   '50000000-0000-0000-0000-000000000001',2,price,'tbank','60000000-0000-0000-0000-000000000001'
            FROM club.entry;
            """);
        var order = Guid.Parse("40000000-0000-0000-0000-000000000001");
        var payment = Guid.Parse("60000000-0000-0000-0000-000000000001");
        var eventId = Guid.NewGuid();
        await using var source = NpgsqlDataSource.Create(bootstrap.ConnectionString);
        async Task<string> Send(int t, int v, Guid id, string outcome, long amount=120000, string currency="RUB",
            string? merchant=null, string provider="tbank", string environment="training",
            Guid? target=null, Guid? transaction=null, bool noScope=false, bool rollback=false)
        {
            await using var c = await source.OpenConnectionAsync();
            await using var tx = await c.BeginTransactionAsync();
            await Sql(c,"SET LOCAL ROLE club_payment_input");
            if (!noScope)
            {
                await using var bind = new NpgsqlCommand("SELECT set_config('club.tenant',$1,true),set_config('club.venue',$2,true)",c);
                bind.Parameters.AddWithValue(t.ToString());
                bind.Parameters.AddWithValue(v.ToString());
                await bind.ExecuteNonQueryAsync();
            }
            await using var cmd = new NpgsqlCommand("SELECT club.record_payment($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",c);
            foreach (var value in new object[] {t,v,provider,environment,merchant ?? $"club-{t}-{v}",
                         target ?? order,transaction ?? payment,id,amount,currency,outcome})
                cmd.Parameters.AddWithValue(value);
            string result = (string)(await cmd.ExecuteScalarAsync())!;
            if (rollback) await tx.RollbackAsync(); else await tx.CommitAsync();
            return result;
        }
        async Task Expect(string sql, string step)
        {
            await using var cmd = new NpgsqlCommand(sql,init);
            Require(await cmd.ExecuteScalarAsync() is true,step);
        }

        Require(await Send(1,1,eventId,"confirmed",noScope:true)=="denied","missing scope");
        Require(await Send(1,1,eventId,"confirmed",provider:"local")=="denied","provider");
        Require(await Send(1,1,eventId,"confirmed",environment:"live")=="denied","environment");
        Require(await Send(1,1,eventId,"confirmed",merchant:"club-2-1")=="denied","merchant");
        Require(await Send(1,1,eventId,"confirmed",target:Guid.NewGuid())=="denied","order");
        Require(await Send(1,1,eventId,"redirect")=="denied","redirect");
        Require(await Send(1,1,eventId,"confirmed",rollback:true)=="applied","aborted attempt");
        await Expect("SELECT NOT EXISTS(SELECT FROM club.payment_event) AND NOT EXISTS(SELECT FROM club.payment_issue)","rollback");
        Require(await Send(1,1,Guid.NewGuid(),"unknown")=="applied","unknown");
        var responses = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Send(1,1,eventId,"confirmed")));
        Require(responses.Count(r=>r=="applied")==1 && responses.Count(r=>r=="duplicate")==7,"duplicate race");
        Require(await Send(1,1,Guid.NewGuid(),"unknown")=="ignored","terminal downgrade");
        Require(await Send(1,1,Guid.NewGuid(),"confirmed")=="ignored","repeat confirmation");
        Require(await Send(1,2,eventId,"declined")=="applied","other venue");
        Require(await Send(2,1,eventId,"unknown")=="applied","other tenant");
        await Expect("""
            SELECT count(*)=3 AND bool_and(NOT disputed AND state=CASE
                WHEN tenant=2 THEN 'unknown' WHEN venue=2 THEN 'declined' ELSE 'confirmed' END)
            FROM club.payment_order
            ""","cross-merchant contamination");
        await RefundProof.Run(init,source,order,payment);
        // Same facts in reverse order. Roll back so later vectors start from the undisputed payment.
        await using (var tx = await init.BeginTransactionAsync())
        {
            await Sql(init,"""
                SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='player';
                UPDATE club.entry SET status='cancelled',version=2 WHERE tenant=1 AND venue=1;
                INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
                SELECT tenant,venue,customer,gen_random_uuid(),decode(repeat('00',32),'hex'),'cancel',id,version,to_jsonb(e)
                FROM club.entry e WHERE tenant=1 AND venue=1;
                """);
            await Expect("""
                SELECT closed AND disputed AND state='confirmed'
                    AND (SELECT count(*)=1 FROM club.payment_issue WHERE reason='late')
                    AND NOT EXISTS(SELECT FROM club.refund_ack)
                FROM club.payment_order WHERE tenant=1 AND venue=1
                ""","confirmation preceding cancellation of an unpaid booking");
            await tx.RollbackAsync();
        }
        Require(await Send(1,1,eventId,"confirmed",120001)=="reused","changed amount");
        Require(await Send(1,1,eventId,"confirmed",120001)=="reused","repeated collision");
        Require(await Send(1,1,eventId,"confirmed",120002)=="reused","second changed amount");
        await Expect("SELECT amount=120001 FROM club.payment_issue WHERE reason='reused'","first discrepancy overwritten");
        Require(await Send(1,1,eventId,"confirmed")=="duplicate","original receipt");
        Require(await Send(1,1,Guid.NewGuid(),"declined")=="conflict","conflicting terminal");
        Require(await Send(1,2,Guid.NewGuid(),"confirmed")=="conflict","positive after refusal");
        Require(await Send(1,2,Guid.NewGuid(),"confirmed",currency:"USD")=="mismatch","currency");
        Require(await Send(1,2,Guid.NewGuid(),"confirmed",transaction:Guid.NewGuid())=="mismatch","transaction");
        Require(await Send(1,2,Guid.NewGuid(),"confirmed",119999)=="mismatch","amount");
        await Expect("""
            SELECT count(*)=6 AND count(*) FILTER(WHERE reason='reused')=1
                AND count(*) FILTER(WHERE reason='conflict')=2 AND count(*) FILTER(WHERE reason='mismatch')=3
            FROM club.payment_issue
            ""","one immutable issue per discrepancy");
        await Expect("""
            SELECT count(*)=1 AND bool_and(tenant=1 AND venue=1 AND amount=120000)
            FROM club.payment_event WHERE outcome='confirmed' AND decision='applied'
            ""","original event overwritten");
        await Expect("SELECT bool_and(disputed=(tenant=1)) FROM club.payment_order","dispute isolation");

        // A genuine cancellation frees the court. No late callback may reclaim it or create a refund.
        await Sql(init,"""
            SET LOCAL club.tenant='2'; SET LOCAL club.venue='1'; SET LOCAL club.actor='player';
            UPDATE club.entry SET status='cancelled',version=2 WHERE tenant=2;
            INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
            SELECT tenant,venue,customer,gen_random_uuid(),decode(repeat('00',32),'hex'),'cancel',id,version,to_jsonb(e)
            FROM club.entry e WHERE tenant=2;
            INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
            SELECT tenant,venue,gen_random_uuid(),'guest',court,coach,starts,ends,price,'confirmed','unpaid',1
            FROM club.entry WHERE tenant=2;
            """);
        Require(await Send(2,1,Guid.NewGuid(),"unknown")=="ignored","unknown after cancellation");
        await Expect("""
            SELECT closed AND state='unknown' AND NOT disputed AND NOT EXISTS(SELECT FROM club.refund_ack)
            FROM club.payment_order WHERE tenant=2
            ""","unknown after cancellation triggered a financial action");
        var late = Guid.NewGuid();
        Require(await Send(2,1,late,"confirmed")=="late","confirmation after cancellation");
        Require(await Send(2,1,late,"confirmed")=="duplicate","duplicate late payment");
        await Expect("""
            SELECT count(*)=2 AND bool_and(payment='unpaid' AND status=CASE customer
                WHEN 'guest' THEN 'confirmed' ELSE 'cancelled' END)
              AND NOT EXISTS(SELECT FROM club.refund_ack)
              AND (SELECT count(*)=1 FROM club.payment_issue WHERE tenant=2 AND reason='late')
            FROM club.entry WHERE tenant=2
            ""","late confirmation side effects");
        await Expect("""
            SELECT closed AND disputed AND state='confirmed'
              FROM club.payment_order WHERE tenant=2
            ""","late confirmation must preserve the provider outcome separately from a cancelled booking");
        Require(await Send(2,1,Guid.NewGuid(),"declined")=="conflict","decline after late confirmation");
        await Expect("""
            SELECT state='confirmed' AND (SELECT count(*)=2 FROM club.payment_issue WHERE tenant=2)
            FROM club.payment_order WHERE tenant=2
            ""","terminal status changed after conflicting callback");
        // The first and the late payment belong to different clubs with the
        // same order identifier. Neither acknowledgement can settle the
        // neighbour's receipt or allow cash input for the declined venue.
        async Task<string> Cash(int tenant, int venue, Guid receipt, string outcome)
        {
            await using var c = await source.OpenConnectionAsync();
            await using var tx = await c.BeginTransactionAsync();
            await Sql(c,"SET LOCAL ROLE club_payment_input");
            await using var scope = new NpgsqlCommand(
                "SELECT set_config('club.tenant',$1,true),set_config('club.venue',$2,true)",c);
            scope.Parameters.AddWithValue(tenant.ToString());
            scope.Parameters.AddWithValue(venue.ToString());
            await scope.ExecuteNonQueryAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT club.record_cash_event($1,$2,'training',$3,$4,'sale',$4,$5,120000,'RUB',$6)
                """,c);
            foreach (var value in new object[] {tenant,venue,$"club-{tenant}-{venue}",order,receipt,outcome})
                cmd.Parameters.AddWithValue(value);
            string result = (string)(await cmd.ExecuteScalarAsync())!;
            await tx.CommitAsync();
            return result;
        }

        var receiptId = Guid.NewGuid();
        Require(await Cash(1,2,receiptId,"confirmed")=="denied","cash on declined order");
        var deliveries = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Cash(1,1,receiptId,"confirmed")));
        Require(deliveries.Count(r=>r=="applied")==1 && deliveries.Count(r=>r=="duplicate")==7,
            "cash replay race");
        Require(await Cash(2,1,receiptId,"unknown")=="applied","late cash merchant isolation");
        var finals = await Task.WhenAll(Cash(2,1,Guid.NewGuid(),"confirmed"),Cash(2,1,Guid.NewGuid(),"declined"));
        Require(finals.Count(r=>r=="applied")==1 && finals.Count(r=>r=="conflict")==1,"competing cash outcomes");
        await Expect("""
            SELECT count(*)=4 AND count(*) FILTER(WHERE tenant=1 AND venue=1 AND decision='applied'
                AND outcome='confirmed')=1
              AND count(*) FILTER(WHERE tenant=2 AND venue=1 AND decision='applied' AND outcome<>'unknown')=1
              AND count(*) FILTER(WHERE tenant=2 AND venue=1 AND decision='conflict')=1
              AND count(*) FILTER(WHERE tenant=2 AND venue=1 AND outcome='unknown')=1
            FROM club.cash_event
            ""","cash evidence after concurrency");
        Console.WriteLine("Cash race: eight deliveries, one sale, competing late outcomes, two clubs and declined venue OK.");
        await Sql(init,"""
            DELETE FROM club.cash_event;
            DELETE FROM club.refund_event; DELETE FROM club.refund_part;
            DELETE FROM club.payment_issue; DELETE FROM club.payment_event; DELETE FROM club.payment_order;
            DELETE FROM club.outbox; DELETE FROM club.receipt; DELETE FROM club.entry;
            """);
        Console.WriteLine("Payment events: three merchants, eight contenders, late, replay, mismatch, rollback and isolation OK.");
    }
}
