using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Only for a freshly initialized, disposable cluster. Neither the seed nor EXPLAIN
// is part of an HTTP route. The reader is the existing single-connection application pool.
internal static class ReceiptReadProof
{
    private static readonly DateTimeOffset First = ClubRules.SlotTime("2044-02-01", "09:00");
    private static DateTimeOffset Time(int i) => First.AddDays(i / 36).AddHours(i / 3 % 12);
    private static Guid Id(int i) => Guid.Parse(FormattableString.Invariant($"40000000-0000-0000-0000-{i + 1:D12}"));
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task Seed(NpgsqlConnection init, int from, int count, CancellationToken ct, bool client = false)
    {
        var items = Enumerable.Range(from, count).Select(i =>
        {
            var t = Time(i);
            var cmd = new ClubCommand(Id(i), "book", null, null, ClubRules.Date(t), ClubRules.Time(t),
                i % 3 + 1, false, ClubRules.Price(t), client ? null : "player");
            return (Id: Id(i), Start: t.UtcDateTime, Court: cmd.Court!.Value, Price: cmd.Price!.Value,
                Person: client ? 0 : i % 5 == 0 ? 4 : 3,
                Hash: Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd))));
        }).ToArray();
        // Reuse the same IDs, slots and staff in A1, A2 and B. Public numbers differ.
        await using var q = new NpgsqlCommand("""
            WITH batch AS MATERIALIZED (
                SELECT * FROM unnest($1::uuid[], $2::timestamptz[], $3::int[], $4::bigint[], $5::int[], $6::text[])
                    AS x(id,starts,court,price,person,hash)
            ), added AS (
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
                SELECT t,v,id,'player',court,false,starts,starts+interval '1 hour',price,'confirmed','unpaid',1
                FROM batch CROSS JOIN (VALUES (1,1),(1,2),(2,1)) site(t,v)
                RETURNING *
            )
            INSERT INTO club.receipt(tenant,venue,staff_id,actor,request_id,fingerprint,action,entry_id,version,
                                     snapshot,tariff_revision)
            SELECT e.tenant,e.venue,b.person,CASE WHEN b.person=0 THEN 'player' ELSE 'admin' END,
                e.id,decode(b.hash,'hex'),'book',e.id,1,
                to_jsonb(e)||jsonb_build_object('pricing',jsonb_build_object('format',1,'tenant',e.tenant,
                    'venue',e.venue,'entry',e.id,'version',1,'tariffRevision',1,'amounts',
                    jsonb_build_object('currency','RUB','court',e.price,'coach',null,'total',e.price))),1
            FROM added e JOIN batch b USING(id)
            """, init);
        q.Parameters.AddWithValue(items.Select(x => x.Id).ToArray());
        q.Parameters.AddWithValue(items.Select(x => x.Start).ToArray());
        q.Parameters.AddWithValue(items.Select(x => x.Court).ToArray());
        q.Parameters.AddWithValue(items.Select(x => x.Price).ToArray());
        q.Parameters.AddWithValue(items.Select(x => x.Person).ToArray());
        q.Parameters.AddWithValue(items.Select(x => x.Hash).ToArray());
        Require(await q.ExecuteNonQueryAsync(ct) == count * 3, "Incomplete receipt fixture");
        await using var stats = new NpgsqlCommand("ANALYZE club.entry; ANALYZE club.receipt", init);
        await stats.ExecuteNonQueryAsync(ct);
    }

    // A second employee moves every tenth booking, including the target, out of the original
    // window. Its creator cannot read the peer's move journal to discover what changed.
    private static async Task MoveTenth(NpgsqlConnection init, CancellationToken ct)
    {
        var changes = Enumerable.Range(1, 360).Select(n =>
        {
            var i = n * 10 - 1;
            var t = Time(i).AddDays(105);
            var key = Guid.Parse(FormattableString.Invariant($"50000000-0000-0000-0000-{i + 1:D12}"));
            var cmd = new ClubCommand(key, "move", Id(i), 1, ClubRules.Date(t), ClubRules.Time(t),
                (i + 1) % 3 + 1, false, ClubRules.Price(t), null);
            return (Id: Id(i), Key: key, Hash: Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd))));
        }).ToArray();
        await using var q = new NpgsqlCommand("""
            WITH batch AS MATERIALIZED (
                SELECT * FROM unnest($1::uuid[], $2::uuid[], $3::text[]) AS x(id,request_id,hash)
            ), moved AS (
                UPDATE club.entry SET starts=starts+interval '2520 hours', ends=ends+interval '2520 hours',
                    court=court%3+1, version=2 WHERE id IN (SELECT id FROM batch) AND version=1
                RETURNING *
            )
            INSERT INTO club.receipt(tenant,venue,staff_id,actor,request_id,fingerprint,action,entry_id,version,
                                     snapshot,tariff_revision)
            SELECT e.tenant,e.venue,4,'admin',b.request_id,decode(b.hash,'hex'),'move',e.id,2,
                to_jsonb(e)||jsonb_build_object('pricing',jsonb_build_object('format',1,'tenant',e.tenant,
                    'venue',e.venue,'entry',e.id,'version',2,'tariffRevision',1,'amounts',
                    jsonb_build_object('currency','RUB','court',e.price,'coach',null,'total',e.price))),1
            FROM moved e JOIN batch b USING(id)
            """, init);
        q.Parameters.AddWithValue(changes.Select(x => x.Id).ToArray());
        q.Parameters.AddWithValue(changes.Select(x => x.Key).ToArray());
        q.Parameters.AddWithValue(changes.Select(x => x.Hash).ToArray());
        Require(await q.ExecuteNonQueryAsync(ct) == changes.Length * 3, "Incomplete move history");
        await using var stats = new NpgsqlCommand("ANALYZE club.entry; ANALYZE club.receipt", init);
        await stats.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long[]> Numbers(NpgsqlConnection init, int i, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT array_agg(number ORDER BY tenant,venue) FROM club.entry WHERE id=$1
            """, init);
        q.Parameters.AddWithValue(Id(i));
        var numbers = (long[])(await q.ExecuteScalarAsync(ct))!;
        Require(numbers.Distinct().Count() == 3, "Expected three different public numbers");
        return numbers;
    }

    private static async Task Explain(NpgsqlConnection c, long number, DateTimeOffset? time, int? court,
        string label, CancellationToken ct, bool client)
    {
        await using var q = ClubStore.OriginalReceiptQuery(c, number, time, court, client);
        q.CommandText = "EXPLAIN (ANALYZE, BUFFERS, SETTINGS, TIMING OFF, FORMAT JSON) " + q.CommandText;
        using var doc = JsonDocument.Parse((string)(await q.ExecuteScalarAsync(ct))!);
        var plan = doc.RootElement[0].GetProperty("Plan");
        // PG18 prints per-loop averages as JSON decimals, even at the root (1.00).
        Require(plan.GetProperty("Actual Loops").GetDecimal() == 1m &&
            plan.GetProperty("Actual Rows").GetDecimal() == 1m, "Different receipt plan result");
        var nodes = new List<string>();
        decimal visits = 0;
        void Visit(JsonElement node)
        {
            var name = node.TryGetProperty("Index Name", out var index) ? index : node.GetProperty("Node Type");
            nodes.Add($"{name}:{node.GetProperty("Plan Rows")}/{node.GetProperty("Actual Rows")}x{node.GetProperty("Actual Loops")}");
            if (node.TryGetProperty("Relation Name", out var rel) && rel.GetString() == "receipt")
            {
                var returned = node.GetProperty("Actual Rows").GetDecimal();
                var removed = node.TryGetProperty("Rows Removed by Filter", out var n) ? n.GetDecimal() : 0;
                visits += Math.Max(1m, returned + removed) * node.GetProperty("Actual Loops").GetDecimal();
            }
            if (node.TryGetProperty("Plans", out var children))
                foreach (var child in children.EnumerateArray()) Visit(child);
        }
        Visit(plan);
        // Only plan shape and aggregate counters, no rows or filters.
        Console.WriteLine($"D2 receipt plan {label} visits~{visits} hits={plan.GetProperty("Shared Hit Blocks")} " +
            $"reads={plan.GetProperty("Shared Read Blocks")} temp={plan.GetProperty("Temp Written Blocks")} " +
            $"estimated/actual x loops: {string.Join(" ", nodes)}");
        // Reject the original 3600 probes or a full scan, without requiring a specific plan node.
        Require(visits > 0 && visits < 1000, "Excessive receipt work");
    }

    private static async Task Measure(NpgsqlConnection c, string label, long number, int i, bool byTime,
        CancellationToken ct, int version, bool client = false)
    {
        DateTimeOffset? time = byTime ? Time(i) : null;
        int? court = byTime ? i % 3 + 1 : null;
        var expected = new ClubOriginalReceipt(Id(i), ClubEntry.Reference(number), ClubRules.Date(Time(i)),
            ClubRules.Time(Time(i)), i % 3 + 1, "book", new("RUB", 180000, null, 180000), version);
        var key = byTime ? 0 : number;
        label += byTime ? " time" : " number";
        async Task<double> Read()
        {
            var start = Stopwatch.GetTimestamp();
            var actual = await ClubStore.ReadOriginalReceipt(c, key, time, court, ct, client);
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Require(actual == expected, "Original receipt changed");
            return ms;
        }

        var first = await Read();
        await Explain(c, key, time, court, label, ct, client);
        var timings = new double[100];
        for (int pass = 1; pass <= 3; pass++)
        {
            for (int j = 0; j < timings.Length; j++) timings[j] = await Read();
            Array.Sort(timings);
            Console.WriteLine(FormattableString.Invariant(
                $"D2 receipt ms {label} pass={pass} first={first:F3} n=100 p50/p95/p99={timings[49]:F3}/{timings[94]:F3}/{timings[98]:F3}"));
        }
    }

    private static async Task ReadPhase(NpgsqlDataSource pool, NpgsqlConnection init, int rows, string label,
        int pid, CancellationToken ct, int version = 1)
    {
        var i = rows - 1;
        var ids = await Numbers(init, i, ct);
        var peer = await Numbers(init, 0, ct);
        await using var c = await pool.OpenConnectionAsync(ct);
        Require(c.ProcessID == pid, "Expected the original runtime backend");
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var bind = new NpgsqlCommand("""
            SET TRANSACTION READ ONLY;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='admin';
            SET LOCAL club.staff_id='3';
            SELECT current_user='club_runtime' AND row_security_active('club.entry')
                AND row_security_active('club.receipt') AND current_setting('transaction_read_only')='on'
            """, c))
            Require(await bind.ExecuteScalarAsync(ct) is true, "Expected the scoped application reader");
        foreach (var unavailable in new[] { ids[1], ids[2], peer[0], long.MaxValue })
            Require(await ClubStore.ReadOriginalReceipt(c, unavailable, null, null, ct) is null, "Wrong scope");
        Require(await ClubStore.ReadOriginalReceipt(c, 0, First, 1, ct) is null, "Peer slot visible");
        if (version == 2)
            Require(await ClubStore.ReadOriginalReceipt(c, 0, Time(i).AddDays(105), 1, ct) is null,
                "The new slot was reported as the original");
        await Measure(c, label, ids[0], i, false, ct, version);
        await Measure(c, label, ids[0], i, true, ct, version);
        await tx.RollbackAsync(ct);
    }

    private static async Task ClientPhase(NpgsqlDataSource pool, NpgsqlConnection init, int pid, CancellationToken ct)
    {
        // Keep the earlier administrator sample intact, including all 360 later moves.
        const int from = 210 * 36, count = 3600, target = from + count - 1;
        await Seed(init, from, count, ct, client: true);
        var ids = await Numbers(init, target, ct);
        var byStaff = await Numbers(init, 1, ct);
        await using var c = await pool.OpenConnectionAsync(ct);
        Require(c.ProcessID == pid, "Expected the same backend after staff reads");
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var bind = new NpgsqlCommand("""
            SET TRANSACTION READ ONLY;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='guest';
            SET LOCAL club.staff_id='0';
            SELECT current_user='club_runtime' AND row_security_active('club.entry')
                AND row_security_active('club.receipt') AND current_setting('transaction_read_only')='on'
            """, c))
            Require(await bind.ExecuteScalarAsync(ct) is true, "Expected the scoped client reader");
        Require(await ClubStore.ReadOriginalReceipt(c, ids[0], null, null, ct, true) is null, "Another profile");
        await using (var bind = new NpgsqlCommand("SET LOCAL club.actor='player'", c))
            await bind.ExecuteNonQueryAsync(ct);
        foreach (var unavailable in new[] { ids[1], ids[2], byStaff[0] })
            Require(await ClubStore.ReadOriginalReceipt(c, unavailable, null, null, ct, true) is null,
                "Another site or a staff-created receipt was visible");
        await Measure(c, "client", ids[0], target, false, ct, 1, client: true);
        await Measure(c, "client", ids[0], target, true, ct, 1, client: true);
        await tx.RollbackAsync(ct);
        Console.WriteLine("D2 client receipt profile: 3600 more bookings per site, guest, staff, branch and other club isolated.");
    }

    internal static async Task Run(NpgsqlDataSource pool, NpgsqlConnection init, string indexes)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = budget.Token;
        int pid;
        await using (var c = await pool.OpenConnectionAsync(ct)) pid = c.ProcessID;
        Console.WriteLine($"D2 receipt profile PG={init.PostgreSqlVersion} Npgsql={typeof(NpgsqlConnection).Assembly.GetName().Version} " +
            $"cpu={Environment.ProcessorCount} readers=1 sites=3 perSite=360/3600 staff=80/20");
        await Seed(init, 0, 360, ct);
        await ReadPhase(pool, init, 360, "small", pid, ct);
        await Seed(init, 360, 3240, ct);
        await ReadPhase(pool, init, 3600, "previous", pid, ct);
        // Same assembly, query, data, statistics and app backend. Only bootstrap creates the indexes.
        await using (var install = new NpgsqlCommand(indexes, init))
            await install.ExecuteNonQueryAsync(ct);
        await ReadPhase(pool, init, 3600, "large", pid, ct);
        await MoveTenth(init, ct);
        await ReadPhase(pool, init, 3600, "moved", pid, ct, 2);
        await ClientPhase(pool, init, pid, ct);
        Console.WriteLine("D2 receipt profile: same application SELECT and backend, exact quote, peer, branch and other club isolated.");
    }
}
