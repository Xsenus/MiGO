using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

internal static class EnrolledHoldEffectsProof
{
    private static readonly Guid A=Id(1,1),B=Id(1,2),Venue=Id(2,1),A2=Id(2,2),Account=Id(3,6),ASession=Id(5,6),
        Court2=Id(3,2),Coach=Id(3,3);

    internal static async Task<int> RunMissingRecorderAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected) return 2;
        var login=await Console.In.ReadLineAsync();
        var main=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(login)||!StandSocket.IsPassword(main)) return 2;
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ct=budget.Token;
            await using var actor=PersistentBookingMoveProof.Source(socket,"migo_d6b4b_a",login!);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",main!);
            await using var owner=await admin.OpenConnectionAsync(ct);
            await using var writer=await actor.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(writer,socket.Run,"migo_d6b4b_a",ct);
            var h=RecoveredA2Target;
            var context=new VerifiedVenueCalendarContext("fixture-a",new(ASession,new(A,Account)));
            var day=await DayAsync(owner,A,A2,ct);
            await GrantAsync(owner,day,ct);
            await PublishAsync(owner,day,1,Edition.Normal,ct);
            await SeedAsync(owner,A,h,Court2,day.Start.AddHours(6),day.Start.AddHours(7),ct);
            var before=await ImageAsync(owner,ct);
            var beforeEffects=await ImageEffectsAsync(owner,ct);
            await using(var tx=await writer.BeginTransactionAsync(ct))
            {
                Require(await StandEnrolledExecutor.BindLeaseAsync(writer,tx,context,h,false,ct),"Нужен настоящий exact scope.");
                await PostgresLedgerInsert.LockAsync(writer,tx,A,[Court2,Coach],ct);
                Require(await StandEnrolledExecutor.ApplyAsync(writer,tx,"fixture-d6b5-no-recorder",1,ct) &&
                        await StandEnrolledExecutor.PendingAsync(writer,tx,"fixture-d6b5-no-recorder",ct) &&
                        await ImageAsync(owner,ct)==before,"Нужны реальные SQL эффекты до FK, а не ранний отказ.");
                try
                {
                    await tx.CommitAsync(ct);
                    throw new ProofFailure("FK пропустил enrolled receipt без recorder/audit.");
                }
                catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.ForeignKeyViolation &&
                                                  ex.ConstraintName=="d6b5_receipt_requires_audit") { }
            }
            Require(await ImageAsync(owner,ct)==before&&await ImageEffectsAsync(owner,ct)==beforeEffects,
                "Отсутствие recorder оставило часть ledger/receipt/effects.");
            Console.WriteLine("Enrolled effects D6B5: before any recorder exists, actual pending pair/receipt reaches deferred FK 23503, all effects roll back; the mandatory audit check is non-vacuous.");
            return 0;
        }
        catch(Exception e)
        {
            var safe=e is ProofFailure?e.Message:e is PostgresException pg?$"{pg.SqlState}/{pg.ConstraintName}":e.GetType().Name;
            Console.Error.WriteLine($"Enrolled effects D6B5 runtime: no-recorder: {safe}");
            return 1;
        }
    }

    internal static HolderTarget RecoveredA2Target=>new(A2,Id(8,81),Id(9,81));

    internal static async Task<(long Audit,long Outbox)> CountAsync(NpgsqlConnection observer,Guid tenant,HolderTarget h,
        CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM migo_d6b5_effect.audit_transition a
                     WHERE (tenant_id,venue_id,booking_id,snapshot_id)=(@t,@v,@b,@s)),
                   (SELECT count(*) FROM migo_d6b5_effect.outbox_event o
                     WHERE (tenant_id,venue_id,booking_id,snapshot_id)=(@t,@v,@b,@s))
            """,observer);
        q.Parameters.AddWithValue("t",tenant);q.Parameters.AddWithValue("v",h.Venue);
        q.Parameters.AddWithValue("b",h.Booking);q.Parameters.AddWithValue("s",h.Snapshot);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Нет независимого exact effect count.");
        return (rows.GetInt64(0),rows.GetInt64(1));
    }

    internal static async Task<string> ImageEffectsAsync(NpgsqlConnection observer,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT jsonb_build_array(
              (SELECT jsonb_agg(to_jsonb(a) ORDER BY tenant_id,venue_id,booking_id,snapshot_id) FROM migo_d6b5_effect.audit_transition a),
              (SELECT jsonb_agg(to_jsonb(o) ORDER BY tenant_id,venue_id,booking_id,snapshot_id) FROM migo_d6b5_effect.outbox_event o))::text
            """,observer);
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Нет независимого immutable effects image.");
    }

    internal static async Task VerifyObserversAsync(StandSocket socket,string keyA,string keyB,CancellationToken ct)
    {
        await using var fromA=PersistentBookingMoveProof.Source(socket,"migo_d6b5_reader_a",keyA);
        await using var fromB=PersistentBookingMoveProof.Source(socket,"migo_d6b5_reader_b",keyB);
        await using var a=await fromA.OpenConnectionAsync(ct);
        await using var b=await fromB.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(a,socket.Run,"migo_d6b5_reader_a",ct);
        await PersistentBookingMoveProof.IdentityAsync(b,socket.Run,"migo_d6b5_reader_b",ct);
        Require(a.ProcessID!=b.ProcessID,"Нужны независимые backend scoped observer.");
        Require(await Aggregate(a,A,Venue,ct)==(1,1)&&await Aggregate(b,B,Venue,ct)==(1,1)&&
                await Aggregate(a,B,Venue,ct)==(0,0)&&await Aggregate(b,A,Venue,ct)==(0,0)&&
                await Aggregate(a,A,Venue,ct,A2)==(0,0)&&await Aggregate(a,A,Venue,ct,Venue)==(1,1)&&
                await Aggregate(a,A,A2,ct)==(0,0)&&await Aggregate(a,null,null,ct)==(0,0),
            "Raw observer получает только свою A1/B1 типизированную metadata, не empty/чужую область.");
        await using var denied=new NpgsqlCommand("SELECT booking_id FROM migo_d6b5_effect.audit_transition",a);
        try { await denied.ExecuteScalarAsync(ct); }
        catch(PostgresException e) when(e.SqlState==PostgresErrorCodes.InsufficientPrivilege) { return; }
        throw new ProofFailure("У наблюдателя не должно быть сырых идентификаторов книги.");
    }

    private static async Task<(long,long)> Aggregate(NpgsqlConnection reader,Guid? t,Guid? v,CancellationToken ct,
        Guid? requestedVenue=null)
    {
        await using var tx=await reader.BeginTransactionAsync(ct);
        await using(var init=new NpgsqlCommand("SET TRANSACTION READ ONLY",reader,tx))
            await init.ExecuteNonQueryAsync(ct);
        if(t is { } tenant && v is { } venue)
        {
            Require(await PostgresVenueAuthority.BindTenantAsync(reader,tx,tenant,ct),"Нет tenant binding observer.");
            await using var scope=new NpgsqlCommand("SELECT set_config('migo.d6b5_reader_venue_id',@v,true)",reader,tx);
            scope.Parameters.AddWithValue("v",venue.ToString("D"));
            await scope.ExecuteNonQueryAsync(ct);
        }
        // Основной запрос без предметного фильтра; отдельно намеренная raw попытка спросить уже существующую A2.
        await using var q=new NpgsqlCommand("""
            SELECT (SELECT count(event_version) FROM migo_d6b5_effect.audit_transition
                       WHERE @request::uuid IS NULL OR venue_id=@request),
                   (SELECT count(event_version) FROM migo_d6b5_effect.outbox_event
                       WHERE @request::uuid IS NULL OR venue_id=@request)
            """,reader,tx);
        q.Parameters.AddWithValue("request",NpgsqlTypes.NpgsqlDbType.Uuid,(object?)requestedVenue??DBNull.Value);
        await using var r=await q.ExecuteReaderAsync(ct);
        Require(await r.ReadAsync(ct),"Нет результата RLS счётчика.");
        return (r.GetInt64(0),r.GetInt64(1));
    }

    private static Guid Id(int family,int id)=>Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");
    private static void Require(bool ok,string message) { if(!ok)throw new ProofFailure(message); }
}
