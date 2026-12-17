using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal enum D6BStatus { Denied, Expired, Promoted, Replay, StoreError, Indeterminate }
internal readonly record struct D6BResult(D6BStatus Status, Guid Booking=default, Guid Snapshot=default);
internal readonly record struct D6BPending(int Pid,string Xid);

// Исполнитель проверочной команды, не сервис D4/D5. Начального customer entitlement здесь нет.
// Проверяется именно известный fixture intent. Ни один prior Hold UUID сам по себе не даёт полномочий.
internal static class D6BFixturePromotionWriter
{
    private static readonly Guid Principal=Guid.Parse("80000000-0000-0000-0000-000000000001");

    internal static async Task<D6BResult> PromoteAsync(NpgsqlConnection c,FixtureScope scope,D3Request exact,string key,
        CancellationToken cancellation,Func<D6BPending,CancellationToken,Task>? beforeCommit=null)
    {
        // Как D4: не принимаем намерения разной точности, которые PostgreSQL округлил бы к одному окну.
        if(exact.Start.UtcTicks<=0 || exact.End.UtcTicks>=DateTime.MaxValue.Ticks || exact.Start>=exact.End
            || exact.Start.UtcTicks%10!=0 || exact.End.UtcTicks%10!=0
            || key.Length is <1 or >64 || key.Any(x=>!char.IsAsciiLetterOrDigit(x) && x!='-'))
            return new(D6BStatus.Denied);
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(7));
        var ct=budget.Token;
        var committing=false;
        try
        {
            await using var tx=await c.BeginTransactionAsync(ct);
            await D6FixtureHoldWriter.BindAsync(c,tx,scope.Tenant,ct);
            await using(var q=new NpgsqlCommand("SELECT migo_d6b_fixture.allowed_venue(@tenant,@venue)",c,tx))
            {
                Scope(q,scope);
                if(await q.ExecuteScalarAsync(ct) is not true)
                    return new(D6BStatus.Denied);
            }
            await D6FixtureHoldWriter.LockTenantAsync(c,tx,scope.Tenant,ct);
            await PostgresLedgerInsert.LockAsync(c,tx,scope.Tenant,
                exact.Coach is { } coach?[exact.Court.Resource,coach.Resource]:[exact.Court.Resource],ct);
            var phase=await MatchAsync(c,tx,scope,exact,ct);
            if(phase is not ("held" or "confirmed"))
                return new(phase=="expired"?D6BStatus.Expired:D6BStatus.Denied);
            var digest=Fingerprint(scope,exact);
            var known=await FindReceiptAsync(c,tx,scope,exact,key,digest,ct);
            if(known is not null)
                return known.Value && phase=="confirmed"?new(D6BStatus.Replay,exact.Booking,exact.Snapshot):new(D6BStatus.Denied);
            if(phase!="held")
                return new(D6BStatus.Denied);

            await using(var promote=new NpgsqlCommand("""
                WITH n AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS observed)
                UPDATE migo_booking.booking b SET state='confirmed'
                FROM n WHERE (b.tenant_id,b.id,b.current_snapshot_id)=(@tenant,@booking,@snapshot)
                    AND b.state='held' AND n.observed<b.expires_at
                """,c,tx))
            {
                Exact(promote,scope,exact);
                if(await promote.ExecuteNonQueryAsync(ct)!=1)
                    return new(D6BStatus.Expired);
            }
            await using(var pair=new NpgsqlCommand("""
                UPDATE migo_booking.allocation SET state='confirmed'
                WHERE (tenant_id,booking_id,snapshot_id,venue_id)=(@tenant,@booking,@snapshot,@venue) AND state='held'
                """,c,tx))
            {
                Exact(pair,scope,exact);
                if(await pair.ExecuteNonQueryAsync(ct)!=(exact.Coach is null?1:2))
                    throw new InvalidOperationException("D6B не изменил полный существующий комплект.");
            }

            await using(var claim=new NpgsqlCommand("""
                INSERT INTO migo_d4_confirm.receipt(tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
                VALUES (@tenant,@principal,'confirm_booking',@key,@digest,@venue,@booking,@snapshot)
                """,c,tx))
            {
                Exact(claim,scope,exact);
                claim.Parameters.AddWithValue("principal",Principal);
                claim.Parameters.AddWithValue("key",key);
                claim.Parameters.AddWithValue("digest",digest);
                if(await claim.ExecuteNonQueryAsync(ct)!=1)
                    throw new InvalidOperationException("Нет одной синтетической квитанции D6B.");
            }

            if(beforeCommit is not null)
                await beforeCommit(await WitnessAsync(c,tx,scope,exact,ct),ct);
            ct.ThrowIfCancellationRequested();
            committing=true;
            await tx.CommitAsync(ct);
            return new(D6BStatus.Promoted,exact.Booking,exact.Snapshot);
        }
        catch(PostgresException ex) when(!committing && ex.SqlState==PostgresErrorCodes.CheckViolation &&
            ex.ConstraintName=="d6_hold_booking_transition")
        {
            return new(D6BStatus.Expired); // DB trigger независимо проверяет момент перехода после lock.
        }
        catch(Exception ex) when(ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if(committing) return new(D6BStatus.Indeterminate); // Нет невидимого retry при неизвестном COMMIT.
            cancellation.ThrowIfCancellationRequested();
            return new(D6BStatus.StoreError);
        }
    }

    private static async Task<string?> MatchAsync(NpgsqlConnection c,NpgsqlTransaction tx,FixtureScope scope,D3Request wanted,
        CancellationToken ct)
    {
        // SELECT FOR UPDATE требует UPDATE policy и видит только held; terminal replay читает без row lock,
        // но под тем же tenant/resource order. Ни одна ветка не заменяет исходный immutable snapshot.
        await using(var rowLock=new NpgsqlCommand("""
            SELECT 1 FROM migo_booking.booking WHERE (tenant_id,id,current_snapshot_id)=(@tenant,@booking,@snapshot)
              AND state='held' FOR UPDATE
            """,c,tx))
        {
            Exact(rowLock,scope,wanted);
            await rowLock.ExecuteScalarAsync(ct);
        }

        await using var q=new NpgsqlCommand("""
            SELECT b.state
            FROM migo_booking.booking b JOIN migo_booking.booking_snapshot s
              ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot_id)
            WHERE (b.tenant_id,b.id,s.id,s.venue_id)=(@tenant,@booking,@snapshot,@venue)
              AND s.version=1 AND s.game=tstzrange(@start,@end,'[)') AND s.coach_required=@pair
              AND (SELECT count(a.id) FROM migo_booking.allocation a WHERE
                (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=(s.tenant_id,s.booking_id,s.id,s.venue_id) AND (
                  (a.kind='court' AND (a.id,a.requirement_id,a.resource_id,a.during)=
                                      (@court_allocation,@court_requirement,@court,tstzrange(@court_from,@court_to,'[)')))
                  OR (@pair AND a.kind='coach' AND (a.id,a.requirement_id,a.resource_id,a.during)=
                                      (@coach_allocation,@coach_requirement,@coach,tstzrange(@coach_from,@coach_to,'[)'))))
                )=CASE WHEN @pair THEN 2 ELSE 1 END
            """,c,tx);
        Exact(q,scope,wanted);
        q.Parameters.AddWithValue("start",wanted.Start); q.Parameters.AddWithValue("end",wanted.End);
        q.Parameters.AddWithValue("pair",wanted.Coach is not null);
        Resource("court",wanted.Court);
        Resource("coach",wanted.Coach??new(Guid.Empty,Guid.Empty,Guid.Empty,0,0));
        return await q.ExecuteScalarAsync(ct) as string;

        void Resource(string name,D3Resource r)
        {
            q.Parameters.AddWithValue(name,r.Resource);
            q.Parameters.AddWithValue(name+"_requirement",r.Requirement);
            q.Parameters.AddWithValue(name+"_allocation",r.Allocation);
            q.Parameters.AddWithValue(name+"_from",wanted.Start.AddSeconds(-r.Before));
            q.Parameters.AddWithValue(name+"_to",wanted.End.AddSeconds(r.After));
        }
    }

    private static async Task<bool?> FindReceiptAsync(NpgsqlConnection c,NpgsqlTransaction tx,FixtureScope scope,D3Request exact,
        string key,byte[] digest,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT booking_id,snapshot_id,venue_id,fingerprint
            FROM migo_d4_confirm.receipt WHERE tenant_id=@tenant AND principal_id=@principal
              AND operation='confirm_booking' AND command_key=@key
            """,c,tx);
        q.Parameters.AddWithValue("tenant",scope.Tenant);
        q.Parameters.AddWithValue("principal",Principal);
        q.Parameters.AddWithValue("key",key);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        return r.GetGuid(0)==exact.Booking && r.GetGuid(1)==exact.Snapshot && r.GetGuid(2)==scope.Venue &&
            CryptographicOperations.FixedTimeEquals(r.GetFieldValue<byte[]>(3),digest);
    }

    private static async Task<D6BPending> WitnessAsync(NpgsqlConnection c,NpgsqlTransaction tx,FixtureScope scope,
        D3Request r,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT pg_catalog.pg_current_xact_id()::text FROM migo_booking.booking b
            WHERE (b.tenant_id,b.id,b.current_snapshot_id)=(@tenant,@booking,@snapshot) AND b.state='confirmed'
              AND (SELECT count(a.id) FROM migo_booking.allocation a
                   WHERE (a.tenant_id,a.booking_id,a.snapshot_id)=(b.tenant_id,b.id,b.current_snapshot_id) AND a.state='confirmed')=@count
              AND EXISTS(SELECT FROM migo_d4_confirm.receipt receipt
                         WHERE (receipt.tenant_id,receipt.booking_id,receipt.snapshot_id,receipt.venue_id)=
                               (b.tenant_id,b.id,b.current_snapshot_id,@venue))
            """, c,tx);
        Exact(q,scope,r);
        q.Parameters.AddWithValue("count",r.Coach is null?1:2);
        var xid=await q.ExecuteScalarAsync(ct) as string ??
            throw new InvalidOperationException("Нет pending подтверждённого комплекта + квитанции в данной PostgreSQL tx.");
        return new(c.ProcessID,xid);
    }

    private static byte[] Fingerprint(FixtureScope scope,D3Request r)
    {
        // У этого fixture namespace не тот же digest, что у новой записи D4. Не храним payload, не логируем ключ.
        var co=r.Coach is { } coach?Part(coach):"none";
        var canon=string.Create(CultureInfo.InvariantCulture,
            $"stand-promote:v1\n{scope.Tenant:D}/{scope.Venue:D}/{r.Booking:D}/{r.Snapshot:D}\n{r.Start.UtcTicks/10}/{r.End.UtcTicks/10}\n{Part(r.Court)}\n{co}");
        return SHA256.HashData(Encoding.ASCII.GetBytes(canon));
        static string Part(D3Resource a)=>string.Create(CultureInfo.InvariantCulture,
            $"{a.Resource:D}/{a.Requirement:D}/{a.Allocation:D}/{a.Before}/{a.After}");
    }

    private static void Scope(NpgsqlCommand q,FixtureScope scope)
    {
        q.Parameters.AddWithValue("tenant",scope.Tenant);
        q.Parameters.AddWithValue("venue",scope.Venue);
    }

    private static void Exact(NpgsqlCommand q,FixtureScope scope,D3Request r)
    {
        Scope(q,scope);
        q.Parameters.AddWithValue("booking",r.Booking);
        q.Parameters.AddWithValue("snapshot",r.Snapshot);
    }
}
