using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal static class D6BookingHoldProof
{
    private static readonly FixtureScope A1=new(Id(1,1),Id(2,1)), A2=new(Id(1,1),Id(2,2)), B1=new(Id(1,2),Id(2,1));
    private static readonly Guid Court1=Id(3,1), Court2=Id(3,2), Coach=Id(3,3);
    private static readonly DateTimeOffset Day=new(2045,1,25,0,0,0,TimeSpan.Zero);

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected) return 2;
        string[] credentials=new string[3];
        for(var i=0;i<credentials.Length;i++)
        {
            var credential=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(credential)) return 2;
            credentials[i]=credential!;
        }

        var stage="идентичности PG18";
        try
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var ct=deadline.Token;
            await using var sourceA=Source(socket,"migo_d6_hold_a",credentials[0]);
            await using var sourceB=Source(socket,"migo_d6_hold_b",credentials[1]);
            await using var admin=Source(socket,"migo_bootstrap",credentials[2]);
            await using var actor=await sourceA.OpenConnectionAsync(ct);
            await using var contender=await sourceA.OpenConnectionAsync(ct);
            await using var other=await sourceB.OpenConnectionAsync(ct);
            await using var observe=await admin.OpenConnectionAsync(ct);
            await using var blocker=await admin.OpenConnectionAsync(ct);
            await VerifyIdentityAsync(actor,socket.Run,"migo_d6_hold_a",ct);
            await VerifyIdentityAsync(contender,socket.Run,"migo_d6_hold_a",ct);
            await VerifyIdentityAsync(other,socket.Run,"migo_d6_hold_b",ct);
            await VerifyIdentityAsync(observe,socket.Run,"migo_bootstrap",ct);
            await VerifyIdentityAsync(blocker,socket.Run,"migo_bootstrap",ct);
            Require(new[] {actor.ProcessID,contender.ProcessID,other.ProcessID,observe.ProcessID,blocker.ProcessID}.Distinct().Count()==5,
                "Нет независимых физических backend.");

            stage="RLS, живой hold, попытка раннего release";
            var live=Request(1,8,Court1,Coach);
            var sharesLive=Request(2,8,Court2,Coach);
            Require(await D6FixtureHoldWriter.HoldAsync(actor,A1,live,ct) is {Outcome:D6Outcome.Held,Attempts:1},"Нет исходной пары.");
            var original=await ImageAsync(observe,A1,live,ct);
            Require(original is {State:"held",Allocations:"held,held",Snapshots:1,Requirements:2,Expired:false},
                "Удержание не зафиксировало весь комплект.");
            Require(await D6FixtureHoldWriter.HoldAsync(contender,A2,sharesLive,ct) is {Outcome:D6Outcome.Busy,Expired:0}
                && await ImageAsync(observe,A2,sharesLive,ct)==Absent && await ImageAsync(observe,A1,live,ct)==original,
                "Живой shared coach не должен освобождаться или оставить частичную пару.");
            Require(await D6FixtureHoldWriter.HoldAsync(other,B1,live,ct) is {Outcome:D6Outcome.Held}
                && await D6FixtureHoldWriter.HoldAsync(actor,B1,Request(3,12,Court1),ct) is {Outcome:D6Outcome.Unavailable}
                && await RawVisibleAsync(actor,null,ct)==0 && await RawVisibleAsync(actor,B1.Tenant,ct)==0
                && await RawVisibleAsync(actor,A1.Tenant,ct)==2
                && await RawVisibleAsync(other,B1.Tenant,ct)==1,"Смена GUC не должна давать чтение/запись другого арендатора.");
            var bOriginal=await ImageAsync(observe,B1,live,ct);
            await using (var foreign=await actor.BeginTransactionAsync(ct))
            {
                await D6FixtureHoldWriter.BindAsync(actor,foreign,B1.Tenant,ct);
                await using var update=new NpgsqlCommand("UPDATE migo_booking.booking SET state='expired' WHERE id=@id",actor,foreign);
                update.Parameters.AddWithValue("id",live.Booking);
                Require(await update.ExecuteNonQueryAsync(ct)==0,"Чужой GUC не даёт прямого UPDATE существующей брони.");
                await foreign.RollbackAsync(ct);
            }
            await using (var confirmAttempt=await actor.BeginTransactionAsync(ct))
            {
                await D6FixtureHoldWriter.BindAsync(actor,confirmAttempt,A1.Tenant,ct);
                await using var insert=new NpgsqlCommand("""
                    INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state) VALUES (@tenant,@id,@snapshot,'confirmed')
                    """,actor,confirmAttempt);
                insert.Parameters.AddWithValue("tenant",A1.Tenant);
                insert.Parameters.AddWithValue("id",Guid.NewGuid());
                insert.Parameters.AddWithValue("snapshot",Guid.NewGuid());
                try
                {
                    await insert.ExecuteNonQueryAsync(ct);
                    throw new ProofFailure("Hold-only fixture получила право на Confirm.");
                }
                catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege) { }
            }
            await RejectedAsync(actor,A1,live,"UPDATE migo_booking.booking SET state='expired' WHERE id=@id",
                PostgresErrorCodes.CheckViolation,"d6_hold_booking_transition",ct);
            await RejectedAsync(actor,A1,live,"UPDATE migo_booking.allocation SET state='released' WHERE booking_id=@id AND resource_id=@court",
                PostgresErrorCodes.ForeignKeyViolation,"d6_allocation_follows_booking",ct);
            Require(await ImageAsync(observe,A1,live,ct)==original,"Раннее/частичное освобождение изменило live pair.");

            stage="реальные часы после ожидания на ресурсе, расширение old pair";
            var old=Request(4,10,Court1,Coach,coachBefore:60);
            var unrelated=Request(5,11,Court1,Coach);
            var replaces=Request(6,9,Court2,Coach,coachAfter:1);
            var competitor=Request(7,9,Court2,Coach,coachAfter:1);
            Require(await D6FixtureHoldWriter.HoldAsync(actor,A1,unrelated,ct,TimeSpan.FromMilliseconds(1200)) is {Outcome:D6Outcome.Held},
                "Не создано отдельное непересекающееся удержание.");
            // Та же A1 пара начинается в 10, конфликт — только за счёт буферов тенантного тренера.
            Require(await D6FixtureHoldWriter.HoldAsync(actor,A1,old,ct,TimeSpan.FromMilliseconds(1500)) is {Outcome:D6Outcome.Held},
                "Нет краткой PG lease для проверки ожидания.");
            var unrelatedImage=await ImageAsync(observe,A1,unrelated,ct);
            var oldImage=await ImageAsync(observe,A1,old,ct);
            Require(oldImage.Expires is not null,"У старой записи нет PostgreSQL срока.");
            var expires=oldImage.Expires!.Value;
            await using (var held=await blocker.BeginTransactionAsync(ct))
            {
                // Независимый D3-подобный участник берёт один canonical resource без tenant gate и освобождает его после срока.
                await PostgresLedgerInsert.LockAsync(blocker,held,A1.Tenant,[Coach],ct);
                var pending=D6FixtureHoldWriter.HoldAsync(actor,A2,replaces,ct);
                await WaitAsync(observe,actor.ProcessID,blocker.ProcessID,expires,pending,ct);
                Require(await ImageAsync(observe,A2,replaces,ct)==Absent &&
                    await ImageAsync(observe,A1,old,ct)==oldImage,"До release lock наблюдатель видит только исходные строки.");
                var next=D6FixtureHoldWriter.HoldAsync(contender,A2,competitor,ct);
                await PastAsync(observe,expires,ct);
                Require(unrelatedImage.Expires is { } unrelatedExpiry &&
                    await D6FixtureHoldWriter.ClockAsync(observe,null,ct)>=unrelatedExpiry,
                    "Непересекающееся удержание должно действительно истечь к конкуренции.");
                await held.CommitAsync(ct);
                var results=await Task.WhenAll(pending,next);
                Require(results.Count(x=>x is {Outcome:D6Outcome.Held,Attempts:2,Expired:1})==1 &&
                        results.Count(x=>x is {Outcome:D6Outcome.Busy,Expired:0})==1,
                    "Только один конкурент должен атомарно освободить исходный полный набор и получить новый.");
                var winner=results[0].Outcome==D6Outcome.Held?replaces:competitor;
                var loser=winner==replaces?competitor:replaces;
                Require(await ImageAsync(observe,A2,winner,ct) is {State:"held",Allocations:"held,held",Snapshots:1,Requirements:2}
                        && await ImageAsync(observe,A2,loser,ct)==Absent,"Со второй попыткой сохранена не целая пара или остался проигравший.");
            }
            Require(await ImageAsync(observe,A1,old,ct) == oldImage with {State="expired",Allocations="released,released",Expired=true}
                    && await ImageAsync(observe,A1,unrelated,ct)==unrelatedImage
                    && await ImageAsync(observe,B1,live,ct)==bOriginal,
                "Нельзя изменить снимок/время старой пары, истечь непересекающееся или перехватить другой tenant.");
            await RejectedAsync(actor,A1,old,"UPDATE migo_booking.booking SET state='confirmed' WHERE id=@id",
                PostgresErrorCodes.CheckViolation,"d6_hold_booking_transition",ct);
            await RejectedAsync(actor,A1,old,"UPDATE migo_booking.booking SET state='held' WHERE id=@id",
                PostgresErrorCodes.CheckViolation,"d6_hold_booking_transition",ct);
            await RejectedAsync(actor,A1,old,"UPDATE migo_booking.allocation SET state='held' WHERE booking_id=@id",
                PostgresErrorCodes.CheckViolation,"d6_hold_allocation_transition",ct);
            Console.WriteLine("Booking hold D6A: scoped temporary LOGINs, live shared-coach busy, early and one-sided release denied; " +
                "actual PG backend waits across TTL, fresh ordered expansion yields exactly one A2 pair, unrelated expired hold and B unchanged; late resurrection rejected.");

            stage="GiST отказ второго ресурса и полный rollback истечения";
            var shortCourt=Request(8,14,Court1);
            var fixedCoach=Request(9,14,Court2,Coach);
            var obstructed=Request(10,14,Court1,Coach);
            await ConfirmSeedAsync(blocker,A2,fixedCoach,ct);
            Require(await D6FixtureHoldWriter.HoldAsync(actor,A1,shortCourt,ct,TimeSpan.FromMilliseconds(1400)) is {Outcome:D6Outcome.Held},
                "Не создан временный корт для отрицательной пробы.");
            var exactBefore=await ImageAsync(observe,A1,shortCourt,ct);
            var confirmedBefore=await ImageAsync(observe,A2,fixedCoach,ct);
            D6Result losing;
            await using (var held=await blocker.BeginTransactionAsync(ct))
            {
                // Старый hold только на court: попытка уже держит полный набор. На той же tx старый now()
                // остался бы до срока: тогда не было бы ни release, ни успешного первого INSERT до второго GiST.
                await PostgresLedgerInsert.LockAsync(blocker,held,A1.Tenant,[Court1],ct);
                D6ClockWitness? afterExpiry=null;
                var pending=D6FixtureHoldWriter.HoldAsync(actor,A1,obstructed,ct,
                    afterFirstAllocation:witness=>afterExpiry=witness);
                var until=exactBefore.Expires!.Value;
                var blockedXid=await WaitAsync(observe,actor.ProcessID,blocker.ProcessID,until,pending,ct);
                Require(blockedXid!="unassigned","Физическая tx должна уже иметь XID до истечения.");

                await PastAsync(observe,until,ct);
                await held.CommitAsync(ct);
                losing=await pending;
                Require(afterExpiry is { } applied && applied.Pid==actor.ProcessID &&
                    applied.Xid==blockedXid && applied.Observed>=until,
                    "Те же PostgreSQL PID/XID должны дойти под свежими часами до истечения и первого INSERT.");

            }
            Require(losing is {Outcome:D6Outcome.Busy,Attempts:1,InsertedCourt:true,Expired:0}
                && await ImageAsync(observe,A1,shortCourt,ct)==exactBefore
                && await ImageAsync(observe,A2,fixedCoach,ct)==confirmedBefore
                && await ImageAsync(observe,A1,obstructed,ct)==Absent,
                "Отказ GiST на тренере не должен оставить ни release, ни новую запись/назначение.");
            Require(await D6FixtureHoldWriter.HoldAsync(actor,A1,Request(11,14,Court1),ct)
                    is {Outcome:D6Outcome.Held,Expired:1} &&
                    await ImageAsync(observe,A1,shortCourt,ct)==exactBefore with {State="expired",Allocations="released",Expired=true}
                    && await CleanAsync(actor,ct) && await CleanAsync(contender,ct),
                "Повтор допустим только как новая команда после известного rollback; LOCAL scope должен очиститься.");
            Console.WriteLine("Booking hold D6A: same-transaction clock after observed wait reaches real GiST second-resource reject; prior expiry and pending court/snapshot roll back; " +
                "fresh explicit court-only command and clean connections proven.");
            return 0;
        }
        catch(Exception ex) when(ex is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            var safe=ex switch { ProofFailure f=>f.Message,PostgresException pg=>$"SQLSTATE {pg.SqlState}",_=>ex.GetType().Name };
            Console.Error.WriteLine($"Booking hold D6A runtime: {stage}: {safe}");
            return 1;
        }
    }

    private sealed record Image(string State,DateTimeOffset? Expires,bool Expired,string Allocations,long Snapshots,long Requirements,string ImmutableFacts);
    private static readonly Image Absent=new("",null,false,"",0,0,"[null, null, null, null]");

    private static async Task<Image> ImageAsync(NpgsqlConnection c,FixtureScope scope,D3Request r,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT COALESCE((SELECT state FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@id),''),
                   (SELECT expires_at FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@id),
                   COALESCE((SELECT expired_at>=expires_at FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@id),false),
                   COALESCE((SELECT string_agg(state,',' ORDER BY kind) FROM migo_booking.allocation WHERE tenant_id=@tenant AND booking_id=@id),''),
                   (SELECT count(*) FROM migo_booking.booking_snapshot WHERE tenant_id=@tenant AND booking_id=@id),
                   (SELECT count(*) FROM migo_booking.snapshot_requirement WHERE tenant_id=@tenant AND booking_id=@id),
                   jsonb_build_array(
                      (SELECT jsonb_agg(to_jsonb(b)-'state'-'allocation_state'-'expired_at') FROM migo_booking.booking b
                         WHERE tenant_id=@tenant AND id=@id),
                      (SELECT jsonb_agg(to_jsonb(s) ORDER BY id) FROM migo_booking.booking_snapshot s
                         WHERE tenant_id=@tenant AND booking_id=@id),
                      (SELECT jsonb_agg(to_jsonb(r) ORDER BY id) FROM migo_booking.snapshot_requirement r
                         WHERE tenant_id=@tenant AND booking_id=@id),
                      (SELECT jsonb_agg(to_jsonb(a)-'state' ORDER BY id) FROM migo_booking.allocation a
                         WHERE tenant_id=@tenant AND booking_id=@id)
                   )::text
            """,c);
        q.Parameters.AddWithValue("tenant",scope.Tenant);
        q.Parameters.AddWithValue("id",r.Booking);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Нет снимка книги.");
        return new(rows.GetString(0),rows.IsDBNull(1)?null:rows.GetFieldValue<DateTimeOffset>(1),rows.GetBoolean(2),
            rows.GetString(3),rows.GetInt64(4),rows.GetInt64(5),rows.GetString(6));
    }

    private static async Task RejectedAsync(NpgsqlConnection c,FixtureScope scope,D3Request r,string sql,string state,
        string constraint,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await D6FixtureHoldWriter.BindAsync(c,tx,scope.Tenant,ct);
        await D6FixtureHoldWriter.LockTenantAsync(c,tx,scope.Tenant,ct);
        Guid[] resources=r.Coach is { } coach?[r.Court.Resource,coach.Resource]:[r.Court.Resource];
        await PostgresLedgerInsert.LockAsync(c,tx,scope.Tenant,resources,ct);
        await using var q=new NpgsqlCommand(sql, c, tx);
        q.Parameters.AddWithValue("id",r.Booking);
        q.Parameters.AddWithValue("court",r.Court.Resource);
        try
        {
            Require(await q.ExecuteNonQueryAsync(ct)>0,"Негативный тест не нашёл существующую запись.");
            await tx.CommitAsync(ct);
        }
        catch(PostgresException ex) when(ex.SqlState==state && ex.ConstraintName==constraint) { return; }
        throw new ProofFailure("Ожидаемое ограничение перехода не сработало.");
    }

    private static async Task ConfirmSeedAsync(NpgsqlConnection c,FixtureScope scope,D3Request r,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await D6FixtureHoldWriter.BindAsync(c,tx,scope.Tenant,ct);
        await D6FixtureHoldWriter.LockTenantAsync(c,tx,scope.Tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,scope.Tenant,[r.Court.Resource,r.Coach!.Value.Resource],ct);
        await D3FixtureLedgerWriter.InsertRootAndSnapshotAsync(c,tx,scope,r,ct);
        await D3FixtureLedgerWriter.InsertResourceAsync(c,tx,scope,r,r.Court,"court",ct);
        await D3FixtureLedgerWriter.InsertResourceAsync(c,tx,scope,r,r.Coach!.Value,"coach",ct);
        await tx.CommitAsync(ct);
    }

    private static async Task<long> RawVisibleAsync(NpgsqlConnection c,Guid? tenant,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        if(tenant is { } t) await D6FixtureHoldWriter.BindAsync(c,tx,t,ct);
        await using var q=new NpgsqlCommand("SELECT count(id) FROM migo_booking.booking",c,tx);
        return (long)(await q.ExecuteScalarAsync(ct) ?? -1L);
    }

    private static async Task<string> WaitAsync(NpgsqlConnection observe,int waiting,int holding,DateTimeOffset expiry,Task pending,CancellationToken ct)
    {
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            SELECT COALESCE(backend_xid::text,'unassigned') FROM pg_catalog.pg_stat_activity
            WHERE pid=@waiting AND xact_start<@until
              AND @holding=ANY(pg_catalog.pg_blocking_pids(@waiting))
              AND EXISTS (SELECT FROM pg_catalog.pg_locks WHERE pid=@waiting AND locktype='advisory'
                          AND classid=184161053 AND objsubid=2 AND NOT granted)
            """,observe);
        q.Parameters.AddWithValue("holding",holding); q.Parameters.AddWithValue("waiting",waiting);
        q.Parameters.AddWithValue("until",expiry);
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(budget.Token) is string xid)
            {
                Require(await D6FixtureHoldWriter.ClockAsync(observe,null,budget.Token)<expiry,
                    "Истечение должно завершиться после наблюдённого ожидания, не до него.");
                return xid;
            }
            await Task.Delay(10,budget.Token); // Только частота опроса фактического pg_blocking_pids.
        }
        throw new ProofFailure("Не наблюдалось PostgreSQL ожидание canonical resource.");
    }

    private static async Task PastAsync(NpgsqlConnection c,DateTimeOffset time,CancellationToken ct)
    {
        while(await D6FixtureHoldWriter.ClockAsync(c,null,ct)<time)
            await Task.Delay(10,ct); // Доказательство — clock_timestamp(), не задержка.
    }

    private static async Task<bool> CleanAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT nullif(current_setting('migo.tenant_id',true),'') IS NULL",c);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static NpgsqlDataSource Source(StandSocket socket,string role,string password)=>NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder {Host=socket.Path,Port=StandSocket.Port,Database=StandSocket.Database,Username=role,
            Password=password,SslMode=SslMode.Disable,Pooling=false,Enlist=false,Timeout=2,CommandTimeout=4,IncludeErrorDetail=false}.ConnectionString);

    private static async Task VerifyIdentityAsync(NpgsqlConnection c,string run,string role,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT current_database()='migo_stand' AND session_user=@role AND current_user=session_user
              AND current_setting('migo.stand_run',true)=@run AND current_setting('server_version_num')::int/10000=18
              AND inet_client_addr() IS NULL AND inet_server_addr() IS NULL AND current_setting('listen_addresses')=''
            """,c);
        q.Parameters.AddWithValue("role",role); q.Parameters.AddWithValue("run",run);
        Require(await q.ExecuteScalarAsync(ct) is true,"Требуется marked отдельный PostgreSQL 18.");
    }

    private static D3Request Request(int id,int hour,Guid court,Guid? coach=null,int coachBefore=0,int coachAfter=0)=>
        new(Id(4,id),Id(5,id),Day.AddHours(hour),Day.AddHours(hour+1),new(court,Id(6,id*10),Id(7,id*10),0,0),
            coach is { } co ? new(co,Id(6,id*10+1),Id(7,id*10+1),coachBefore,coachAfter):null);
    private static Guid Id(int family,int n)=>Guid.Parse($"{family}0000000-0000-0000-0000-{n:D12}");
    private static void Require(bool result,string message) { if(!result) throw new ProofFailure(message); }
}
