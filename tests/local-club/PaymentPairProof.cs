using Npgsql;

internal static class PaymentPairProof
{
    private sealed record Purchase(Guid Order, Guid Payment, Guid Event, long Reference);

    // All deliberate changes to evidence use the private bootstrap connection and are rolled back.
    // Read as the actual runtime role. Apply callbacks as the two restricted input roles.
    internal static async Task Run(NpgsqlConnection init)
    {
        await using var tx = await init.BeginTransactionAsync();
        async Task Execute(string sql, params object[] args)
        {
            await using var q = new NpgsqlCommand(sql,init);
            foreach (var arg in args) q.Parameters.AddWithValue(arg);
            await q.ExecuteNonQueryAsync();
        }

        async Task Require(string step, string sql, params object[] args)
        {
            await using var q = new NpgsqlCommand(sql,init);
            foreach (var arg in args) q.Parameters.AddWithValue(arg);
            if (await q.ExecuteScalarAsync() is not true)
                throw new InvalidOperationException($"Payment pair: {step}");
        }

        await Execute("""
            DO $$ DECLARE site record;
            BEGIN
                FOR site IN SELECT tenant,venue FROM club.access WHERE actor='player' LOOP
                    PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true),
                            set_config('club.actor','player',true);
                    INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version,provider)
                    SELECT site.tenant,site.venue,('00000000-0000-4000-8000-00000000000'||c::text)::uuid,
                           'player',c,false,'2001-02-01 09:00Z','2001-02-01 10:00Z',
                           120000,'confirmed','paid',2,'local'
                    FROM generate_series(1,2) c;
                    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
                    SELECT e.tenant,e.venue,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),x.a,e.id,x.v,
                           to_jsonb(e)||jsonb_build_object('payment',x.p,'version',x.v,'provider',CASE WHEN x.v=2 THEN 'local' END)
                    FROM club.entry e CROSS JOIN (VALUES('book',1,'unpaid'),('pay',2,'paid')) AS x(a,v,p)
                    WHERE e.tenant=site.tenant AND e.venue=site.venue;
                END LOOP;
            END $$;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='finance';
            """);
        var rows = new List<Purchase>();
        await using (var q = new NpgsqlCommand("""
            SELECT o.id,o.provider_payment,x.event_id,e.number
            FROM club.payment_order o JOIN club.payment_event x ON (x.tenant,x.venue,x.order_id)=(o.tenant,o.venue,o.id)
            JOIN club.entry e ON (e.tenant,e.venue,e.id)=(o.tenant,o.venue,o.entry_id)
            WHERE o.tenant=1 AND o.venue=1 ORDER BY e.number
            """,init))
        await using (var r = await q.ExecuteReaderAsync())
            while (await r.ReadAsync()) rows.Add(new(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),r.GetInt64(3)));
        if (rows is not [var a,var b] || a.Order==b.Order || a.Payment==b.Payment || a.Event==b.Event ||
            a.Reference==b.Reference) throw new InvalidOperationException("Expected two independent purchases");

        const string period = ",'2001-02-01 09:00Z','2001-02-01 10:00Z')";
        const string summary = " FROM club.review_totals(1,1,'2001-02-01 00:00 Asia/Novosibirsk','2001-02-02 00:00 Asia/Novosibirsk')";
        async Task CheckRows(string cause = "", params long[] failures)
        {
            await Execute("SET LOCAL ROLE club_runtime");
            await Require("wrong rows marked for review","""
                SELECT count(*)=2 AND count(DISTINCT ref)=2 AND bool_and(ref IN ($2,$3))
                    AND bool_and(matched IS NOT DISTINCT FROM (ref<>ALL($1)))
                    AND bool_and(reason IS NOT DISTINCT FROM CASE WHEN ref=ANY($1) THEN $4::text END)
                    AND count(*) FILTER(WHERE NOT matched)=cardinality($1) FROM club.reconciliation(1,1
                """ + period,failures,a.Reference,b.Reference,cause);
            await Execute("SET LOCAL club.actor='owner'");
            await Require("wrong owner counts","""
                SELECT count(*) FILTER(WHERE reason IS NULL AND bookings=2 AND seats=0)=1
                  AND count(*)=CASE WHEN $1=0 THEN 1 ELSE 2 END
                  AND coalesce(sum(bookings) FILTER(WHERE reason=$2 AND seats=0),0)=$1
                """ + summary,failures.Length,cause);
            await Require("owner saw finance rows","SELECT count(*)=0 FROM club.reconciliation(1,1" + period);
            await Execute("SET LOCAL club.actor='finance'");
            foreach (var (tenant,venue) in new[] { (1,2),(2,1) })
            {
                await Execute("SELECT set_config('club.tenant',$1,true),set_config('club.venue',$2,true)",
                    tenant.ToString(),venue.ToString());
                await Require("foreign scope","SELECT count(*)=0 FROM club.reconciliation(1,1" + period);
                await Require("neighbor changed","SELECT count(*)=2 AND count(*) FILTER(WHERE matched AND reason IS NULL)=2 " +
                    "FROM club.reconciliation($1,$2" + period,tenant,venue);
                await Execute("SET LOCAL club.actor='owner'");
                await Require("foreign totals","SELECT count(*)=0" + summary);
                await Require("other owner totals","SELECT count(*)=1 AND bool_and(reason IS NULL AND bookings=2 AND seats=0)"
                    + summary.Replace("(1,1,", "($1,$2,"),tenant,venue);
                await Execute("SET LOCAL club.actor='finance'");
            }
            await Execute("RESET ROLE; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'");
        }

        await CheckRows();
        await tx.SaveAsync("original");
        // A consistent unpaid move still disagrees with a confirmed charge.
        await Execute("""
            UPDATE club.entry SET payment='unpaid',provider=NULL WHERE tenant=1 AND venue=1 AND number=$1
            """,a.Reference);
        await Execute("""
            UPDATE club.receipt r SET action='move',snapshot=to_jsonb(e) FROM club.entry e
            WHERE (r.tenant,r.venue,r.entry_id,r.version)=(e.tenant,e.venue,e.id,e.version)
              AND e.tenant=1 AND e.venue=1 AND e.number=$1
            """,a.Reference);
        await CheckRows("unexpected_charge",a.Reference);
        await tx.RollbackAsync("original");

        // Both neighbors have the same entry IDs and prices. A missing local row must stay visible
        // as a discrepancy. Looking up a neighbor or dropping the purchase would mask it.
        await Execute("""
            DELETE FROM club.receipt r USING club.entry e
            WHERE (r.tenant,r.venue,r.entry_id)=(e.tenant,e.venue,e.id)
              AND e.tenant=1 AND e.venue=1 AND e.number=$1
            """,a.Reference);
        await CheckRows("receipt_history",a.Reference);
        await tx.RollbackAsync("original");

        await Execute("DELETE FROM club.payment_event WHERE tenant=1 AND venue=1 AND order_id=$1",b.Order);
        await Execute("DELETE FROM club.payment_order WHERE tenant=1 AND venue=1 AND id=$1",b.Order);
        await CheckRows("missing_order",b.Reference);
        await tx.RollbackAsync("original");
        Console.WriteLine("Finance page: missing receipt history or order remains visible, sibling IDs isolated.");

        await Execute("""
            UPDATE club.payment_event SET provider_payment=CASE WHEN order_id=$1 THEN $2 ELSE $3 END
            WHERE tenant=1 AND venue=1 AND order_id IN ($1,$4)
            """,a.Order,b.Payment,a.Payment,b.Order);
        await CheckRows("payment_evidence",a.Reference,b.Reference);
        await tx.RollbackAsync("original");

        await Execute("DELETE FROM club.payment_event WHERE tenant=1 AND venue=1 AND order_id=$1",b.Order);
        await CheckRows("payment_evidence",b.Reference);
        await tx.RollbackAsync("original");

        // First change both the order and transaction. Then change only the order.
        foreach (var payment in new[] { b.Payment,a.Payment })
        {
            await Execute("SET LOCAL ROLE club_payment_input");
            await Require("reuse of payment event","""
                SELECT club.record_payment(1,1,'local','training','club-1-1',$1,$2,$3,120000,'RUB','confirmed')='reused'
                """,b.Order,payment,a.Event);
            await Execute("RESET ROLE");
            await CheckRows("payment_evidence",b.Reference);
            await Require("original evidence changed","""
                SELECT count(*)=1 FROM club.payment_event WHERE event_id=$1 AND order_id=$2 AND provider_payment=$3
                """,a.Event,a.Order,a.Payment);
            await Require("changed payment or wrong dispute","""
                SELECT count(*)=6 AND bool_and(state='confirmed' AND disputed=(id=$1) AND held=0 AND returned=0)
                  AND (SELECT count(*)=1 AND bool_and(order_id=$1 AND event_id=$2 AND reason='reused'
                       AND provider_payment=$3) FROM club.payment_issue)
                FROM club.payment_order
                """,b.Order,a.Event,payment);
            await tx.RollbackAsync("original");
        }

        foreach (var other in new[] { b,a })
        {
            var (first,second,id) = (Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
            await Execute("SET LOCAL ROLE club_refund_probe");
            const string reserve = """
                SELECT decision='pending' AND created_now AND NOT disputed_now
                FROM club.reserve_refund(1,1,$1,$2,40000)
                """;
            await Require("reserve first",reserve,a.Order,first);
            await Require("reserve second",reserve,other.Order,second);
            const string settle = """
                SELECT club.resolve_refund(1,1,$1,$2,40000,'local','training','club-1-1',$3,'RUB',$4,'confirmed')=$5
                """;
            await Require("first refund",settle,a.Order,first,a.Payment,id,"confirmed");
            await Require("reuse of refund event",settle,other.Order,second,other.Payment,id,"conflict");
            await Require("original replay",settle,a.Order,first,a.Payment,id,"duplicate");
            await Require("first refund replay","""
                SELECT decision='confirmed' AND NOT created_now AND disputed_now=$3
                FROM club.reserve_refund(1,1,$1,$2,40000)
                """,a.Order,first,other==a);
            await Require("second refund replay","""
                SELECT decision='pending' AND NOT created_now AND disputed_now
                FROM club.reserve_refund(1,1,$1,$2,40000)
                """,other.Order,second);
            await Require("freeze disputed payment","""
                SELECT decision='denied' AND NOT created_now AND disputed_now IS NULL
                FROM club.reserve_refund(1,1,$1,gen_random_uuid(),1)
                """,other.Order);
            await Execute("RESET ROLE");
            await Require("refund evidence","""
                SELECT count(*)=1 AND bool_and(request_id=$1 AND event_id=$2) FROM club.refund_event
                """,first,id);
            await Require("second hold","SELECT state='pending' FROM club.refund_part WHERE request_id=$1",second);
            await Require("balance or scope changed","""
                SELECT count(*)=6 AND bool_and(held=CASE WHEN id=$1 THEN 40000 ELSE 0 END
                  AND returned=CASE WHEN id=$2 THEN 40000 ELSE 0 END AND disputed=(id=$1))
                FROM club.payment_order
                """,other.Order,a.Order);
            await CheckRows("payment_evidence",other==a ? [a.Reference] : [a.Reference,b.Reference]);
            await tx.RollbackAsync("original");
        }
        await CheckRows();
        await tx.RollbackAsync();
        Console.WriteLine("Payment pairs: swapped or missing evidence, reused payment and refund events, isolation OK.");
    }
}
