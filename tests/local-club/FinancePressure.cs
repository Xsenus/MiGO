using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Optional timing exercise. The test executable creates a new database for each run.
// Normal actions and the neighboring report share four club_runtime connections.
internal static class FinancePressure
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    private static string Summary(string name, List<double> samples)
    {
        samples.Sort();
        double P(int p) => samples[(int)Math.Ceiling(samples.Count*p/100d)-1];
        return FormattableString.Invariant($"{name}[{samples.Count}]={P(50):F2}/{P(95):F2}/{P(99):F2}");
    }

    private static async Task Export(NpgsqlDataSource pool, HashSet<long> expected, CancellationToken ct)
    {
        await using var c = await pool.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
        await using (var bind = new NpgsqlCommand("""
            SET LOCAL club.tenant='2'; SET LOCAL club.venue='1'; SET LOCAL club.actor='finance';
            SET LOCAL lock_timeout='2500ms'
            """,c))
            await bind.ExecuteNonQueryAsync(ct);
        await using (var access = new NpgsqlCommand("SELECT club.authorize()",c))
            Require(await access.ExecuteScalarAsync(ct) is true,"Finance profile denied");
        var seen = new HashSet<long>();
        var counts = new Dictionary<(string,string),int>();
        await using var query = new NpgsqlCommand("""
            SELECT * FROM club.reconciliation(2,1,'2044-02-01 02:00Z','2044-02-08 02:00Z')
            """,c);
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                Require(seen.Add(reader.GetInt64(0)) && reader.GetInt64(2)==120000 &&
                        reader.GetBoolean(5) && reader.GetString(6)=="local","Invalid reconciliation row");
                var key = (reader.GetString(3),reader.GetString(4));
                counts[key] = counts.GetValueOrDefault(key)+1;
            }
        }
        Require(expected.SetEquals(seen) && counts.Count==4 && counts[("confirmed","paid")]==63 &&
                counts[("attended","paid")]==63 && counts[("cancelled","requested")]==63 &&
                counts[("cancelled","refunded")]==63,"Wrong club or incorrect report totals");
        await tx.CommitAsync(ct);
    }

    internal static async Task Run(NpgsqlDataSource pool, NpgsqlDataSource dispatch, NpgsqlConnection observer, string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        bool load = mode != "quiet";
        using var gate = new SemaphoreSlim(mode=="bounded" ? 2 : 3);
        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System))
            .AddSingleton(new ClubStaff()).BuildServiceProvider();
        DefaultHttpContext Context() => new() { RequestServices = services };
        var store = new ClubStore(pool);
        var queue = new NoticeQueue(dispatch,1,1);
        var expected = new HashSet<long>();
        await using (var rows = new NpgsqlCommand("SELECT number FROM club.entry WHERE tenant=2 AND venue=1",observer))
        await using (var reader = await rows.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) expected.Add(reader.GetInt64(0));
        Require(expected.Count==252,"Expected one week in the neighboring club");
        var foreignNumbers = expected.Select(ClubEntry.Reference).ToHashSet();
        var day = ClubRules.Date(ClubRules.Midnight(DateTimeOffset.UtcNow).AddDays(4));
        var calendar = new List<double>();
        var booking = new List<double>();
        var leases = new List<double>();
        var lag = new List<double>();
        var reports = new List<double>();
        var waits = new List<double>();
        int lockSamples = 0;
        var ids = new HashSet<Guid>();

        async Task Read(bool record)
        {
            var start = Stopwatch.GetTimestamp();
            var board = await store.Calendar(Context(),"player",ct);
            if (record) calendar.Add(Elapsed(start));
            var json = JsonSerializer.SerializeToElement(board);
            Require(json.GetProperty("bookings").EnumerateArray().All(b => b.GetProperty("date").GetString()==day &&
                    !foreignNumbers.Contains(b.GetProperty("number").GetString()!)),"Foreign booking in the home calendar");
        }

        async Task<ClubResult> Book(bool record)
        {
            var cmd = new ClubCommand(Guid.NewGuid(),"book",null,null,day,"12:00",1,false,120000,null);
            var start = Stopwatch.GetTimestamp();
            var receipt = await store.Execute(Context(),"player",cmd,false,ct);
            if (record) booking.Add(Elapsed(start));
            Require(receipt is { Version:1 } && ids.Add(receipt.Id),"Missing or duplicate confirmation");
            return receipt!;
        }

        async Task Push()
        {
            var pending = (await queue.Claim(ct)).Single();
            Require(await queue.Deliver(pending,ct)==1 && await queue.Finish(pending,true,ct)==1,"Delivery failed");
        }

        async Task<(double Total,double Wait)> Report()
        {
            var start = Stopwatch.GetTimestamp();
            await gate.WaitAsync(ct);
            try
            {
                double wait = Elapsed(start);
                await Export(pool,expected,ct);
                return (Elapsed(start),wait);
            }
            finally { gate.Release(); }
        }

        async Task<double> Probe()
        {
            var start = Stopwatch.GetTimestamp();
            await using var probe = await pool.OpenConnectionAsync(ct);
            return Elapsed(start);
        }

        // Keep the pool warm in both profiles. Ten unrecorded cycles also
        // exercise the booking, cancellation and actual notice delivery paths.
        await Task.WhenAll(Enumerable.Range(0,4).Select(_ => Export(pool,expected,ct)));
        for (int i=0; i<110; i++)
        {
            bool record = i>=10;
            var exports = load ? Task.WhenAll(Report(),Report(),Report()) : Task.FromResult(Array.Empty<(double Total,double Wait)>());
            var read = Read(record);
            var confirm = Book(record);
            // Probe after submitting both home requests. This measures a separate
            // pool acquisition, not the wait inside the two application methods.
            var lease = Probe();
            await using (var sample = new NpgsqlCommand("""
                SELECT EXISTS(SELECT FROM pg_stat_activity WHERE datname=current_database()
                    AND usename='club_runtime' AND wait_event_type='Lock')
                """,observer))
                if (await sample.ExecuteScalarAsync(ct) is true && record) lockSamples++;

            // Dispatch immediately on confirmation, independently of report completion.
            var saved = await confirm;
            await Push();
            await using (var delivered = new NpgsqlCommand("""
                SELECT extract(epoch FROM clock_timestamp()-created)::float8*1000 FROM club.outbox
                WHERE tenant=1 AND venue=1 AND kind='book' AND state='done' ORDER BY created DESC LIMIT 1
                """,observer))
            {
                var delay = (double)(await delivered.ExecuteScalarAsync(ct))!;
                if (record) lag.Add(delay);
            }
            await Task.WhenAll(read,lease,exports);
            if (record)
            {
                leases.Add(await lease);
                foreach (var (total,wait) in await exports)
                {
                    reports.Add(total);
                    waits.Add(wait);
                }
            }
            var cancel = new ClubCommand(Guid.NewGuid(),"cancel",saved.Id,saved.Version,null,null,null,null,null,null);
            Require(await store.Execute(Context(),"player",cancel,false,ct) is { Version:2 } cancelled &&
                    cancelled.Id==saved.Id,"Cancellation changed booking");
            await Push();
        }
        Require(waits.Count==reports.Count && reports.Count==(load ? 300 : 0) && calendar.Count==100 && booking.Count==100 &&
                leases.Count==100 && lag.Count==100,"Incomplete timing samples");
        await using var verify = new NpgsqlCommand("""
            SELECT (SELECT count(*)=110 AND bool_and(status='cancelled' AND version=2)
                FROM club.entry WHERE tenant=1 AND venue=1 AND (starts AT TIME ZONE 'Asia/Novosibirsk')::date=$1)
                AND (SELECT count(*)=220 AND bool_and(tenant=1 AND venue=1 AND state='done') FROM club.outbox)
                AND (SELECT count(*)=220 AND bool_and(tenant=1 AND venue=1) FROM club.inbox)
            """,observer);
        verify.Parameters.AddWithValue(DateOnly.ParseExact(day,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture));
        Require(await verify.ExecuteScalarAsync(ct) is true,"Unexpected stored results");
        Console.WriteLine($"Finance pressure {mode} ms p50/p95/p99: " +
            $"{Summary("calendar",calendar)} {Summary("book",booking)} {Summary("probe",leases)} " +
            $"{Summary("outbox",lag)} lock_samples={lockSamples} " + (load ? Summary("report",reports)+" "+Summary("gate",waits) : "reports=0"));
    }
}
