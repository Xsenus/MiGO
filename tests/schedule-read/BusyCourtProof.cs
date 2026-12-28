using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class BusyCourtProof
{
    private static Guid Id(int family, int n) => Guid.Parse($"{family}0000000-0000-0000-0000-{n:D12}");
    private static readonly Guid A = Id(1,1), B = Id(1,2), V1 = Id(2,1), V2 = Id(2,2), Coach = Id(3,3);
    private static readonly DateTimeOffset Start = new DateTimeOffset(2044,1,15,8,0,0,TimeSpan.Zero).AddTicks(1230);
    private static readonly DateTimeOffset End = Start.AddHours(1);
    private static readonly ScheduleWindow Padded = new(Start.AddSeconds(-60), End.AddSeconds(120));
    private sealed record Scope(string Name, LocalDay Day, Guid Court);

    private static async Task TestAsync(NpgsqlConnection owner, NpgsqlConnection observer,
        List<NpgsqlConnection> actors, CancellationToken ct)
    {
        stage = "bind synthetic scopes";
        var a1 = new Scope("A1", await DayAsync(observer, A, V1, ct), Id(3,1));
        var a2 = new Scope("A2", await DayAsync(observer, A, V2, ct), Id(3,2));
        var b = new Scope("B", await DayAsync(observer, B, V1, ct), Id(3,1));
        Scope[] sites = [a1, a2, b];
        await Exec(owner, """
            INSERT INTO migo_d2_scope.venue_admission
                SELECT tenant_id,account_id,admission_id,'20000000-0000-0000-0000-000000000002'
                FROM migo_session_store.membership_admission WHERE tenant_id='10000000-0000-0000-0000-000000000001';
            INSERT INTO migo_d6b2_fixture.permit SELECT * FROM migo_d2_scope.venue_admission;
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id)
                VALUES ('10000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000091',
                        '70000000-0000-0000-0000-000000000091');
            """, ct);
        foreach (var site in sites)
            await PublishAsync(owner, site.Day, 1, Edition.SplitOpening, ct);

        int samples = 0, tenantWaits = 0, graphWaits = 0, initialDenials = 0;
        async Task<string> Probe(int reader, string expected, bool gated = true, bool graph = true,
            Func<Task>? onWait = null, bool policyWait = false)
        {
            var site = sites[reader == 3 ? 0 : reader];
            var answer = await MeasureAsync(actors[reader], owner, observer, site, Readers[reader], expected,
                gated, graph, onWait, policyWait, ct);
            samples++;
            if (!gated) initialDenials++;
            else if (policyWait) graphWaits++;
            else tenantWaits++;
            return answer;
        }

        // One immutable request across all phases. Only fixture setup, between measurements,
        // advances expired rows through the normal guarded transition.
        async Task Matrix(string phase, Scope? placed)
        {
            for (int i = 0; i < sites.Length; ++i)
            {
                var site = sites[i];
                stage = $"{phase}/{site.Name}";
                var native = await NativeAsync(observer, site, ct);
                var actual = await Probe(i, site == placed ? "Busy" : "Unavailable");
                Console.WriteLine($"Cell {phase} {site.Name} {native.Count} {native.Decision} {actual}");
            }
        }

        await Matrix("no-pair", null);
        foreach (var site in new[] {a2, b, a1})
        {
            stage = $"seed {site.Name}";
            var pair = await SeedPairAsync(owner, site, site == a1 ? 60 : 2, ct);
            await Matrix("only-" + site.Name, site);
            if (site == a1) break;
            stage = "held expires after authority check";
            await Probe(Array.IndexOf(sites, site), "Unavailable", onWait: () => WaitExpiryAsync(observer, pair.Expires, ct),
                policyWait: true);
            stage = "expired still held";
            var expired = await NativeAsync(observer, site, ct);
            Check(expired is (0, AvailabilityDecision.Occupied), "physical expired hold");
            int reader = Array.IndexOf(sites, site);
            await Probe(reader, "Unavailable");
            await RetireAsync(owner, site, pair.Booking, ct);
            stage = "released";
            Check((await NativeAsync(observer, site, ct)).Decision == AvailabilityDecision.Eligible, "released graph");
            await Probe(reader, "Unavailable");
        }

        // Retired or nonmatching graphs never imply a free court. The oracle still sees overlaps.
        foreach (var shape in new[] { Graph.CourtOnly, Graph.Microsecond, Graph.SamePadding, Graph.CoachBuffer, Graph.Adjacent })
        {
            stage = $"graph {shape}";
            var control = await SeedPairAsync(owner, b, 1, ct, shape);
            var expected = shape == Graph.Adjacent ? AvailabilityDecision.Eligible : AvailabilityDecision.Occupied;
            Check(await NativeAsync(observer, b, ct) == (0, expected), "control graph");
            await Probe(2, "Unavailable");
            await WaitExpiryAsync(observer, control.Expires, ct);
            await RetireAsync(owner, b, control.Booking, ct, shape == Graph.CourtOnly ? 2 : 3);
        }
        stage = "pre-existing confirmed pair";
        await SeedPairAsync(owner, b, 0, ct, Graph.Confirmed);
        Check(await NativeAsync(observer, b, ct) == (0, AvailabilityDecision.Occupied), "confirmed control");
        await Probe(2, "Unavailable");

        stage = "expired D1 during verified tenant wait";
        await Exec(owner, """
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
              SELECT tenant_id,account_id,admission_id,'50000000-0000-0000-0000-000000000071',
                     clock_timestamp(),clock_timestamp()+interval '1 second'
              FROM migo_session_store.verified_session WHERE session_id='50000000-0000-0000-0000-000000000006'
            """, ct);
        await Probe(3, "Unavailable", graph: false, onWait: async () =>
        {
            var until = await Scalar<DateTime>(observer, """
                SELECT expires_at FROM migo_session_store.verified_session
                WHERE session_id='50000000-0000-0000-0000-000000000071'
                """, ct);
            await WaitExpiryAsync(observer, until, ct);
        });
        await Probe(3, "Unavailable", gated: false, graph: false);
        await Probe(0, "Busy");
        stage = "wrong transaction mode with a live pair";
        Check(await Scalar<string>(actors[0], "SELECT migo_busy.observe()", ct) == "Unavailable", "read-write mode");
        await using (var tx = await actors[0].BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct))
        {
            await Exec(actors[0], "SET TRANSACTION READ ONLY", ct);
            Check(await Scalar<string>(actors[0], "SELECT migo_busy.observe()", ct) == "Unavailable", "snapshot mode");
            await tx.RollbackAsync(ct);
        }

        long revision = 1;
        foreach (var (kind, decision) in new[] {
            (Edition.GapOpening, AvailabilityDecision.OutsideHours), (Edition.Closed, AvailabilityDecision.ClosedException),
            (Edition.EmptyCourt, AvailabilityDecision.OutsideHours), (Edition.Stale, AvailabilityDecision.Unavailable),
            (Edition.Future, AvailabilityDecision.Unavailable), (Edition.SplitOpening, AvailabilityDecision.Occupied) })
        {
            stage = "D5 " + kind;
            await PublishAsync(owner, a1.Day, ++revision, kind, ct);
            var baseline = await NativeAsync(observer, a1, ct);
            Check(baseline == (1, decision), "native policy decision");
            bool busy = decision == AvailabilityDecision.Occupied;
            await Probe(0, busy ? "Busy" : "Unavailable", graph: busy);
        }

        foreach (var (kind, decision) in new[] {
            ("break", AvailabilityDecision.Break), ("outside", AvailabilityDecision.OutsideHorizon),
            ("missing", AvailabilityDecision.Unavailable), ("ordinal", AvailabilityDecision.Unavailable),
            ("missing-court", AvailabilityDecision.Unavailable), ("timezone", AvailabilityDecision.Unavailable),
            ("over-cap", AvailabilityDecision.Unavailable), ("adjacent", AvailabilityDecision.Occupied) })
        {
            stage = "padded D5 " + kind;
            await PolicyAsync(owner, a1, ++revision, kind, ct);
            Check(await NativeAsync(observer, a1, ct) == (1, decision), "padded policy decision");
            var busy = decision == AvailabilityDecision.Occupied;
            await Probe(0, busy ? "Busy" : "Unavailable", graph: busy);
        }

        stage = "D5 expires while graph is blocked";
        await PublishAsync(owner, a1.Day, ++revision, Edition.ShortLease, ct);
        await Probe(0, "Unavailable", onWait: async () =>
        {
            var until = await Scalar<DateTime>(observer, """
                SELECT valid_until FROM migo_d5_availability.edition
                WHERE tenant_id='10000000-0000-0000-0000-000000000001'
                  AND venue_id='20000000-0000-0000-0000-000000000001' ORDER BY revision DESC LIMIT 1
                """, ct);
            await WaitExpiryAsync(observer, until, ct);
        }, policyWait: true);
        await PublishAsync(owner, a1.Day, ++revision, Edition.SplitOpening, ct);
        await Probe(0, "Busy");

        const string key = " WHERE tenant_id='10000000-0000-0000-0000-000000000001' " +
            "AND venue_id='20000000-0000-0000-0000-000000000001' AND account_id='30000000-0000-0000-0000-000000000006'";
        stage = "inactive venue grant during wait";
        await Probe(0, "Unavailable", graph: false, onWait: () =>
            Exec(owner, "UPDATE migo_c1_read.venue_grant SET active=false" + key, ct));
        await Probe(0, "Unavailable", gated: false, graph: false);
        await Exec(owner, "UPDATE migo_c1_read.venue_grant SET active=true" + key, ct);
        await Probe(0, "Busy");
        // A D2 link cannot be removed while its Hold permit still references it. Test the
        // narrow permit change alone first, then the FK-consistent removal of both.
        foreach (bool removeLink in new[] { false, true })
        {
            stage = removeLink ? "venue admission removed during wait" : "Hold permit removed during wait";
            await Probe(0, "Unavailable", graph: false, onWait: async () =>
            {
                await Exec(owner, "DELETE FROM migo_d6b2_fixture.permit" + key, ct);
                if (removeLink) await Exec(owner, "DELETE FROM migo_d2_scope.venue_admission" + key, ct);
            });
            Check(await Scalar<bool>(observer, "SELECT EXISTS(SELECT FROM migo_d2_scope.venue_admission" + key + ")", ct)
                == !removeLink, "unexpected venue admission state");
            await Probe(0, "Unavailable", gated: false, graph: false);
            if (removeLink)
                await Exec(owner, """
                    INSERT INTO migo_d2_scope.venue_admission VALUES
                      ('10000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000006',
                       '70000000-0000-0000-0000-000000000006','20000000-0000-0000-0000-000000000001')
                    """, ct);
            await Exec(owner, "INSERT INTO migo_d6b2_fixture.permit SELECT * FROM migo_d2_scope.venue_admission" + key, ct);
            await Probe(0, "Busy");
        }
        stage = "committed admission revoke during wait";
        await Probe(0, "Unavailable", graph: false, onWait: () => Exec(owner, """
            UPDATE migo_session_store.membership_admission SET revoked_at=clock_timestamp()
            WHERE tenant_id='10000000-0000-0000-0000-000000000001' AND account_id='30000000-0000-0000-0000-000000000006'
            """, ct));
        await Probe(0, "Unavailable", gated: false, graph: false);
        Console.WriteLine($"Measured {samples} {tenantWaits} {graphWaits} {initialDenials}");
    }

    private static async Task PolicyAsync(NpgsqlConnection owner, Scope site, long revision, string kind, CancellationToken ct)
    {
        await using var tx = await owner.BeginTransactionAsync(ct);
        await OwnerGateAsync(owner, tx, site.Day.Tenant, ct);
        await using var q = new NpgsqlCommand("""
            INSERT INTO migo_d5_availability.edition
                VALUES (@t,@v,@rev,@zone,tstzrange(@lo,@hi,'[)'),clock_timestamp()-interval '1 hour',clock_timestamp()+interval '1 hour');
            INSERT INTO migo_d5_availability.resource_scope
                SELECT @t,@v,@rev,@court,CASE @kind WHEN 'over-cap' THEN 256 WHEN 'missing' THEN 2 ELSE 1 END,
                       CASE WHEN @kind IN ('break','adjacent') THEN 1 ELSE 0 END,0 WHERE @kind<>'missing-court';
            INSERT INTO migo_d5_availability.effective_window
                SELECT @t,@v,@rev,@court,1,CASE WHEN @kind='ordinal' THEN 2 ELSE i END,tstzrange(@lo,@hi,'[)')
                FROM generate_series(1,CASE WHEN @kind='over-cap' THEN 256 ELSE 1 END) i WHERE @kind<>'missing-court';
            INSERT INTO migo_d5_availability.effective_window
                SELECT @t,@v,@rev,@court,2,1,tstzrange(@pause,@pause+interval '1 minute','[)')
                WHERE @kind IN ('break','adjacent','over-cap');
            INSERT INTO migo_d5_availability.publication VALUES (@t,@v,@rev)
            """, owner, tx);
        q.Parameters.AddWithValue("t", site.Day.Tenant);
        q.Parameters.AddWithValue("v", site.Day.Venue);
        q.Parameters.AddWithValue("rev", revision);
        q.Parameters.AddWithValue("zone", kind == "timezone" ? "UTC" : site.Day.Zone);
        q.Parameters.AddWithValue("kind", kind);
        q.Parameters.AddWithValue("court", site.Court);
        q.Parameters.AddWithValue("lo", kind == "outside" ? Padded.Start.AddTicks(10) : site.Day.Start);
        q.Parameters.AddWithValue("hi", site.Day.End);
        q.Parameters.AddWithValue("pause", kind == "break" ? Padded.End.AddTicks(-10) : Padded.End);
        await q.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private enum Graph { Exact, CourtOnly, Microsecond, SamePadding, CoachBuffer, Adjacent, Confirmed }

    private static async Task<(Guid Booking, DateTimeOffset Expires)> SeedPairAsync(NpgsqlConnection c, Scope site,
        int seconds, CancellationToken ct, Graph shape = Graph.Exact)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        var t = site.Day.Tenant;
        await OwnerGateAsync(c, tx, t, ct);
        await PostgresLedgerInsert.LockAsync(c, tx, t, [site.Court,Coach], ct);
        var until = new DateTimeOffset(await Scalar<DateTime>(c, "SELECT clock_timestamp()", ct)).AddSeconds(seconds);
        var start = shape switch {
            Graph.Microsecond => Start.AddTicks(10), Graph.SamePadding => Start.AddSeconds(1),
            Graph.Adjacent => Padded.End.AddSeconds(60), _ => Start };
        var header = new LedgerInsertHeader(t, site.Day.Venue, Guid.NewGuid(), Guid.NewGuid(), start, start.AddHours(1), shape != Graph.CourtOnly);
        int holder = site.Name == "A1" ? 91 : 6;
        bool held = shape != Graph.Confirmed;
        if (held) await PostgresLedgerInsert.InsertEnrolledHoldHeaderAsync(c, tx, header, until, new(Id(3,holder),Id(7,holder)), ct);
        else await PostgresLedgerInsert.InsertHeaderAsync(c, tx, header, ct);
        int shift = shape == Graph.SamePadding ? 1 : 0;
        await PostgresLedgerInsert.InsertAllocationAsync(c, tx, header,
            new(site.Court,Guid.NewGuid(),Guid.NewGuid(),60+shift,120-shift), false, ct, held);
        if (header.RequireCoach)
            await PostgresLedgerInsert.InsertAllocationAsync(c, tx, header,
                new(Coach,Guid.NewGuid(),Guid.NewGuid(),180+shift,shape == Graph.CoachBuffer ? 239 : 240-shift), true, ct, held);
        await tx.CommitAsync(ct);
        return (header.Booking, until);
    }

    private static async Task RetireAsync(NpgsqlConnection owner, Scope site, Guid id, CancellationToken ct, int rows = 3)
    {
        await using var tx = await owner.BeginTransactionAsync(ct);
        await OwnerGateAsync(owner, tx, site.Day.Tenant, ct);
        await PostgresLedgerInsert.LockAsync(owner, tx, site.Day.Tenant, [site.Court,Coach], ct);
        await using var q = new NpgsqlCommand("""
            UPDATE migo_booking.booking SET state='expired' WHERE tenant_id=@t AND id=@id AND state='held';
            UPDATE migo_booking.allocation SET state='released' WHERE tenant_id=@t AND booking_id=@id AND state='held';
            """, owner, tx);
        q.Parameters.AddWithValue("t", site.Day.Tenant);
        q.Parameters.AddWithValue("id", id);
        Check(await q.ExecuteNonQueryAsync(ct) == rows, "fixture retirement");
        await tx.CommitAsync(ct);
    }
}
