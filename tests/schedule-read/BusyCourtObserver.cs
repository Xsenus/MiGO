using MiGO.Api.Modules.Schedule;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class BusyCourtProof
{
    // Independent physical facts, without reader filters or a join on the winner's identity.
    private sealed class CourtLedger(NpgsqlConnection observer, NpgsqlTransaction tx, Scope site) : ICanonicalLedgerReader
    {
        public async ValueTask<ResourceLedgerSnapshot?> ReadAsync(CanonicalResource resource, ScheduleWindow window,
            int take, CancellationToken ct)
        {
            Check(resource == new CanonicalResource(site.Day.Tenant, site.Court) && window == Padded && take == 257, "court only");
            await using var q = new NpgsqlCommand("""
                SELECT venue_id, lower(during), upper(during), state FROM migo_booking.allocation
                WHERE tenant_id=@t AND resource_id=@court AND during && tstzrange(@lo,@hi,'[)')
                  AND state IN ('held','confirmed') LIMIT @take
                """, observer, tx);
            q.Parameters.AddWithValue("t", resource.TenantId);
            q.Parameters.AddWithValue("court", resource.ResourceId);
            q.Parameters.AddWithValue("lo", window.Start);
            q.Parameters.AddWithValue("hi", window.End);
            q.Parameters.AddWithValue("take", take);
            await using var rows = await q.ExecuteReaderAsync(ct);
            var facts = new List<LedgerEntry>();
            while (await rows.ReadAsync(ct))
            {
                var span = new ScheduleWindow(rows.GetDateTime(1), rows.GetDateTime(2));
                facts.Add(new(resource, rows.GetGuid(0), span, LedgerSource.Booking,
                    rows.GetString(3) == "held" ? LedgerState.Held : LedgerState.Confirmed));
            }
            Check(facts.Count <= 1, "fixture physical cardinality");
            return new(resource, window, LedgerFreshness.Current, facts);
        }
    }

    private static async Task<(long Count, AvailabilityDecision Decision)> NativeAsync(NpgsqlConnection observer, Scope site,
        CancellationToken ct)
    {
        await using var tx = await observer.BeginTransactionAsync(ct);
        await Exec(observer, "SET TRANSACTION READ ONLY", ct);
        await using var q = new NpgsqlCommand("""
            SELECT count(*) FROM (
                SELECT b.id FROM migo_booking.booking b
                JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot_id)
                JOIN migo_booking.snapshot_requirement r ON (r.tenant_id,r.booking_id,r.snapshot_id)=(s.tenant_id,s.booking_id,s.id)
                JOIN migo_booking.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id,a.requirement_id)=
                                                  (r.tenant_id,r.booking_id,r.snapshot_id,r.id)
                WHERE b.tenant_id=@t AND b.state='held' AND b.expires_at>clock_timestamp() AND b.holder_venue_id=@v
                  AND s.venue_id=@v AND s.coach_required AND s.game=tstzrange(@start,@end,'[)')
                GROUP BY b.id HAVING count(*)=2 AND bool_and(a.state='held' AND a.venue_id=@v)
                  AND bool_or((a.kind,a.resource_id,r.buffer_before_seconds,r.buffer_after_seconds)=('court',@court,60,120)
                      AND a.during=tstzrange(@lo,@hi,'[)'))
                  AND bool_or((a.kind,a.resource_id,r.buffer_before_seconds,r.buffer_after_seconds)=('coach',@coach,180,240)
                      AND a.during=tstzrange(@clo,@chi,'[)'))
            ) exact
            """, observer, tx);
        q.Parameters.AddWithValue("t", site.Day.Tenant);
        q.Parameters.AddWithValue("v", site.Day.Venue);
        q.Parameters.AddWithValue("court", site.Court);
        q.Parameters.AddWithValue("coach", Coach);
        q.Parameters.AddWithValue("start", Start);
        q.Parameters.AddWithValue("end", End);
        q.Parameters.AddWithValue("lo", Padded.Start);
        q.Parameters.AddWithValue("hi", Padded.End);
        q.Parameters.AddWithValue("clo", Start.AddSeconds(-180));
        q.Parameters.AddWithValue("chi", End.AddSeconds(240));
        var count = (long)(await q.ExecuteScalarAsync(ct))!;
        var facts = await new PostgresEffectiveAvailability(observer, tx).LoadAsync(site.Day.Tenant, site.Day.Venue, site.Court, ct);
        var decision = facts == null ? AvailabilityDecision.Unavailable :
            await new AvailabilityGate(new CourtLedger(observer, tx, site)).EvaluateAsync(
                facts.Policy, new(site.Day.Tenant,site.Court), Padded, ct);
        await tx.RollbackAsync(ct);
        return (count, decision);
    }

    private static async Task<string> MeasureAsync(NpgsqlConnection actor, NpgsqlConnection blocker, NpgsqlConnection observer,
        Scope site, string login, string expected, bool gated, bool graph, Func<Task>? onWait, bool policyWait, CancellationToken ct)
    {
        var before = await ImageAsync(observer, ct);
        await using var hold = await blocker.BeginTransactionAsync(ct);
        var key = $"classid=184161052 AND objid=hashtext('{site.Day.Tenant:D}')::oid AND objsubid=2";
        if (policyWait)
            await Exec(blocker, "LOCK TABLE migo_booking.allocation IN ACCESS EXCLUSIVE MODE", ct);
        else
            await Exec(blocker, $"SELECT pg_advisory_xact_lock(184161052,hashtext('{site.Day.Tenant:D}'))", ct);

        await using var tx = await actor.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await Exec(actor, "SET TRANSACTION READ ONLY", ct);
        // A leftover mutable value must not select the route or the principal.
        await Exec(actor, "SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000002'; " +
                          "SET LOCAL migo.session_subject_id='30000000-0000-0000-0000-000000000091'", ct);
        var identity = await Scalar<string>(actor, "SELECT session_user::text", ct);
        Check(identity == login && await Scalar<bool>(actor, "SELECT pg_current_xact_id_if_assigned() IS NULL", ct), "initial lease");
        await using var call = new NpgsqlCommand("SELECT migo_busy.observe()", actor, tx);
        var result = call.ExecuteReaderAsync(ct);
        if (gated)
        {
            var wait = policyWait ? "locktype='relation' AND relation='migo_booking.allocation'::regclass" :
                $"locktype='advisory' AND {key}";
            string waiting = $"""
                SELECT {blocker.ProcessID}=ANY(pg_blocking_pids({actor.ProcessID}))
                   AND EXISTS (SELECT FROM pg_locks WHERE pid={actor.ProcessID} AND NOT granted AND {wait})
                """;
            while (!await Scalar<bool>(observer, waiting, ct))
            {
                if (result.IsCompleted) { await result; throw new InvalidOperationException("missing wait"); }
                await Task.Delay(5, ct);
            }
            if (policyWait)
                Check(await Scalar<bool>(observer, $"""
                    SELECT EXISTS(SELECT FROM pg_locks WHERE pid={actor.ProcessID} AND locktype='advisory'
                                  AND granted AND {key})
                    """, ct), "missing live gate before expiry");
            if (onWait != null) await onWait();
            Check(!result.IsCompleted && await Scalar<bool>(observer, waiting, ct), "lost wait");
            await hold.CommitAsync(ct);
        }

        string observed;
        await using (var row = await result)
        {
            Check(row.FieldCount == 1 && row.GetFieldType(0) == typeof(string) && await row.ReadAsync(ct), "scalar");
            observed = row.GetString(0);
            Check(observed == expected && !await row.ReadAsync(ct) && !await row.NextResultAsync(ct), "unexpected decision");
        }
        Check(await Scalar<bool>(actor, "SELECT pg_current_xact_id_if_assigned() IS NULL", ct), "assigned XID");
        Check(await Scalar<bool>(observer, $"""
            SELECT count(*) FILTER (WHERE locktype='advisory' AND granted AND {key})={(gated ? 1 : 0)}
               AND count(*) FILTER (WHERE locktype='advisory')={(gated ? 1 : 0)}
               AND count(*) FILTER (WHERE locktype IN ('tuple','transactionid')
                                     OR locktype='relation' AND mode<>'AccessShareLock')=0
               AND (count(*) FILTER (WHERE relation IN ('migo_booking.booking'::regclass,'migo_booking.allocation'::regclass,
                   'migo_booking.snapshot_requirement'::regclass,'migo_booking.booking_snapshot'::regclass))>0)={graph}
            FROM pg_locks WHERE pid={actor.ProcessID}
            """, ct), "live locks");
        await tx.RollbackAsync(ct);
        if (!gated) await hold.RollbackAsync(ct);
        Check(await Scalar<bool>(actor, """
            SELECT nullif(current_setting('migo.tenant_id',true),'') IS NULL
               AND nullif(current_setting('migo.session_subject_id',true),'') IS NULL AND session_user=current_user
            """, ct), "LOCAL residue");
        Check(await Scalar<bool>(observer, $"""
            SELECT NOT EXISTS (SELECT FROM pg_locks WHERE pid={actor.ProcessID} AND locktype IN ('advisory','tuple','transactionid'))
            """, ct) && before == await ImageAsync(observer, ct), "post-rollback state");
        return $"{identity} {observed}";
    }

    private static async Task VerifyAsync(NpgsqlConnection owner, CancellationToken ct)
    {
        stage = "ACL and native constraints";
        var sql = File.ReadAllText(Fixture + "verify.sql");
        Check(await Scalar<bool>(owner, sql, ct), "invalid grants");
    }
}
