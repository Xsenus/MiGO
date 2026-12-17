using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal static class D6BookingPromotionProof
{
    private static readonly FixtureScope A1=new(Id(1,1),Id(2,1)),A2=new(Id(1,1),Id(2,2)),B1=new(Id(1,2),Id(2,1));
    private static readonly Guid Court1=Id(3,1),Court2=Id(3,2),Coach=Id(3,3);
    private static readonly DateTimeOffset Day=new(2046,2,10,0,0,0,TimeSpan.Zero);
    private sealed class InjectedAbort : InvalidOperationException;

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected) return 2;
        string[] passwords=new string[5];
        for(var i=0;i<passwords.Length;i++)
        {
            var value=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(value)) return 2;
            passwords[i]=value!;
        }

        var stage="role/PG18 identity";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct=budget.Token;
            await using var holderSource=Source(socket,"migo_d6_hold_a",passwords[0]);
            await using var foreignSource=Source(socket,"migo_d6_hold_b",passwords[1]);
            await using var promoterSource=Source(socket,"migo_d6b_promote_a1",passwords[2]);
            await using var promoterBSource=Source(socket,"migo_d6b_promote_b1",passwords[3]);
            await using var admin=Source(socket,"migo_bootstrap",passwords[4]);
            await using var holder=await holderSource.OpenConnectionAsync(ct);
            await using var holderB=await foreignSource.OpenConnectionAsync(ct);
            await using var promoter=await promoterSource.OpenConnectionAsync(ct);
            await using var promoterB=await promoterBSource.OpenConnectionAsync(ct);
            await using var observe=await admin.OpenConnectionAsync(ct);
            await using var blocker=await admin.OpenConnectionAsync(ct);
            var cList=new[]{holder,holderB,promoter,promoterB,observe,blocker};
            var roles=new[]{"migo_d6_hold_a","migo_d6_hold_b","migo_d6b_promote_a1","migo_d6b_promote_b1","migo_bootstrap","migo_bootstrap"};
            for(var i=0;i<cList.Length;i++) await IdentityAsync(cList[i],socket.Run,roles[i],ct);
            Require(cList.Select(c=>c.ProcessID).Distinct().Count()==6,"Нужны физически раздельные backend.");

            stage="original scope/intent and promotion-first native lock";
            var original=Request(1,9,Court1,Coach);
            var competing=Request(2,9,Court2,Coach);
            await HeldAsync(holder,A1,original);
            await HeldAsync(holderB,B1,original); // Те же локальные IDs и физические ключи в другом tenant.
            var start=await ReadAsync(observe,A1,original,ct);
            var foreign=await ReadAsync(observe,B1,original,ct);
            Require(start is {State:"held",Allocations:"held,held",Receipts:0,Expires:not null}
                    && foreign is {State:"held",Allocations:"held,held",Receipts:0,Expires:not null},
                "Нет полного held снимка в обоих клубах.");
            Require(await PromoteAsync(promoter,A2,original,"fixture-a2") is {Status:D6BStatus.Denied}
                && await PromoteAsync(promoter,B1,original,"fixture-b") is {Status:D6BStatus.Denied}
                && await PromoteAsync(promoter,A1,original with {Court=original.Court with {After=3}},"fixture-intent") is {Status:D6BStatus.Denied}
                && await PromoteAsync(promoter,A1,original with {Snapshot=Guid.NewGuid()},"fixture-snapshot") is {Status:D6BStatus.Denied}
                && await PromoteAsync(promoter,A1,original with {Start=original.Start.AddTicks(1)},"fixture-submicrosecond") is {Status:D6BStatus.Denied}
                && await ReadAsync(observe,A1,original,ct)==start && await ReadAsync(observe,B1,original,ct)==foreign,
                "Чужие tenant/venue, неверный snapshot или padded intent не должны писать.");
            await VerifyOldHolderCannotPromoteAsync(holder,A1,original,ct);
            Require(await ReadAsync(observe,A1,original,ct)==start,
                "D6A fixture actor не должен получить Confirm после новой миграции.");
            var written=new TaskCompletionSource<D6BPending>(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmGate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending=PromoteAsync(promoter,A1,original,"fixture-a1-wins",async (observed,token)=>
            {
                written.SetResult(observed);
                await confirmGate.Task.WaitAsync(token);
            });
            try
            {
                Require(await Task.WhenAny(written.Task,pending).WaitAsync(ct)==written.Task,
                    "Promotion не дошла до реальной pending пары и receipt.");
                var native=await written.Task;
                Require(native.Pid==promoter.ProcessID && native.Xid.Length>0 && await ReadAsync(observe,A1,original,ct)==start,
                    "Снаружи видна ещё не закоммиченная пара или указан не тот backend.");
                var next=D6FixtureHoldWriter.HoldAsync(holder,A2,competing,ct);
                await WaitAsync(observe,holder.ProcessID,promoter.ProcessID,184161052,next,ct);
                confirmGate.SetResult();
                Require(await pending is {Status:D6BStatus.Promoted} result && result.Booking==original.Booking
                        && result.Snapshot==original.Snapshot && await next is {Outcome:D6Outcome.Busy}
                        && await ReadAsync(observe,A2,competing,ct)==Empty,
                    "Ожидается ровно один результат: promotion existing pair, не новая пара у конкурента.");
            }
            finally { confirmGate.TrySetResult(); }
            var confirmed=await ReadAsync(observe,A1,original,ct);
            Require(confirmed is {State:"confirmed",Allocations:"confirmed,confirmed",Receipts:1,WithinTtl:true}
                && confirmed.Facts==start.Facts && confirmed.Expires==start.Expires,
                "Promotion изменил исходный snapshot, ключи/окна назначения или TTL.");
            Require(await PromoteAsync(promoter,A1,original,"fixture-a1-wins") is {Status:D6BStatus.Replay} replay
                    && replay.Booking==original.Booking && replay.Snapshot==original.Snapshot
                    && await PromoteAsync(promoter,A1,original,"fixture-different-key") is {Status:D6BStatus.Denied}
                    && await PromoteAsync(promoter,A1,original with {End=original.End.AddTicks(1)},"fixture-a1-wins") is {Status:D6BStatus.Denied}
                    && await ReadAsync(observe,A1,original,ct)==confirmed && await ReadAsync(observe,B1,original,ct)==foreign
                    && await PromoteAsync(promoterB,B1,original,"fixture-a1-wins") is {Status:D6BStatus.Promoted},
                "Exact replay должен дать те же IDs без лишней квитанции/update, клуб B независим.");
            Console.WriteLine("Booking promotion D6B1: exact venue/snapshot/resources/windows; native promotion-first blocks conflicting Hold, " +
                "immutable same A1 pair and one D4 receipt; replay unchanged, B can promote the same local IDs independently.");

            stage="expiry wins real resource wait";
            var expiring=Request(3,13,Court1,Coach);
            var replacement=Request(4,13,Court2,Coach);
            await HeldAsync(holder,A1,expiring,TimeSpan.FromMilliseconds(1450));
            var previous=await ReadAsync(observe,A1,expiring,ct);
            Require(previous.Expires is not null,"Короткий fixture hold должен иметь реальный PG срок.");
            await using(var held=await blocker.BeginTransactionAsync(ct))
            {
                await PostgresLedgerInsert.LockAsync(blocker,held,A1.Tenant,[Coach],ct);
                var late=PromoteAsync(promoter,A1,expiring,"fixture-expired-does-not-win");
                await WaitAsync(observe,promoter.ProcessID,blocker.ProcessID,184161053,late,ct,previous.Expires);
                var takeover=D6FixtureHoldWriter.HoldAsync(holder,A2,replacement,ct);
                await WaitAsync(observe,holder.ProcessID,promoter.ProcessID,184161052,takeover,ct);
                await PastAsync(observe,previous.Expires!.Value,ct);
                await held.CommitAsync(ct);
                Require(await late is {Status:D6BStatus.Expired} &&
                        await takeover is {Outcome:D6Outcome.Held,Expired:1,Attempts:2},
                    "Запущенная до TTL promotion не должна победить после lock wait; D6A должен получить новый hold.");
            }
            var expired=await ReadAsync(observe,A1,expiring,ct);
            Require(expired is {State:"expired",Allocations:"released,released",Receipts:0} && expired.Facts==previous.Facts
                && await ReadAsync(observe,A2,replacement,ct) is {State:"held",Allocations:"held,held",Receipts:0}
                && await PromoteAsync(promoter,A1,expiring,"fixture-expired-does-not-win") is {Status:D6BStatus.Expired}
                && await ReadAsync(observe,A1,expiring,ct)==expired,"Истёкшие IDs не оживают после новой A2 пары.");
            Require(await PromoteAsync(promoter,A2,replacement,"fixture-existing-a2-denied") is {Status:D6BStatus.Denied}
                && await RawVisibleAsync(promoter,A1.Tenant,replacement.Booking,ct)==0
                && await RawVisibleAsync(promoter,B1.Tenant,original.Booking,ct)==0
                && await RawVisibleAsync(promoter,A1.Tenant,original.Booking,ct)==1,
                "RLS актёра A1 не должен читать существующую A2 бронь или тот же ID клуба B даже с чужим GUC.");

            stage="D6A Hold-first owns native tenant gate";
            var abandoned=Request(6,19,Court1,Coach);
            var successor=Request(7,19,Court1,Coach);
            await HeldAsync(holder,A1,abandoned,TimeSpan.FromMilliseconds(1450));
            var frozen=await ReadAsync(observe,A1,abandoned,ct);
            Require(frozen.Expires is not null,"Для обратного порядка нужен реальный deadline удержания.");
            await using(var resource=await blocker.BeginTransactionAsync(ct))
            {
                await PostgresLedgerInsert.LockAsync(blocker,resource,A1.Tenant,[Coach],ct);
                var replace=D6FixtureHoldWriter.HoldAsync(holder,A1,successor,ct);
                await WaitAsync(observe,holder.ProcessID,blocker.ProcessID,184161053,replace,ct,frozen.Expires);
                var displaced=PromoteAsync(promoter,A1,abandoned,"fixture-hold-first");
                await WaitAsync(observe,promoter.ProcessID,holder.ProcessID,184161052,displaced,ct,frozen.Expires);
                Require(await ReadAsync(observe,A1,abandoned,ct)==frozen &&
                    await ReadAsync(observe,A1,successor,ct)==Empty,"Пока держит ресурс, видна только прежняя пара.");
                await PastAsync(observe,frozen.Expires!.Value,ct);
                await resource.CommitAsync(ct);
                Require(await replace is {Outcome:D6Outcome.Held,Attempts:1,Expired:1}
                    && await displaced is {Status:D6BStatus.Expired},
                    "Владелец tenant gate должен закоммитить новую A1 пару прежде последующей неуспешной promotion.");
            }
            Require(await ReadAsync(observe,A1,abandoned,ct) is {State:"expired",Allocations:"released,released",Receipts:0} lost
                    && lost.Facts==frozen.Facts
                    && await ReadAsync(observe,A1,successor,ct) is {State:"held",Allocations:"held,held",Receipts:0},
                "В обратном порядке поздняя promotion оставляет старые ID и ровно новую held пару.");

            stage="deferred commit and post-write rollback";
            var atomic=Request(5,16,Court1,Coach);
            await HeldAsync(holder,A1,atomic);
            var exactBefore=await ReadAsync(observe,A1,atomic,ct);
            await InvalidCommitAsync(promoter,A1,atomic,full:true,"d6b_promotion_requires_receipt",ct);
            await InvalidCommitAsync(promoter,A1,atomic,full:false,"d6_allocation_follows_booking",ct);
            Require(await ReadAsync(observe,A1,atomic,ct)==exactBefore,"Deferred отказы не должны оставить изменений.");
            var fault=false;
            try
            {
                await PromoteAsync(promoter,A1,atomic,"fixture-promotion-rollback",async (witness,token)=>
                {
                    Require(witness.Pid==promoter.ProcessID && witness.Xid.Length>0 &&
                        await ReadAsync(observe,A1,atomic,token)==exactBefore,
                        "Нужны реальные pending эффекты под одним PID/XID, невидимые независимому backend.");
                    throw new InjectedAbort();
                });
            }
            catch(InjectedAbort) { fault=true; }
            Require(fault && await ReadAsync(observe,A1,atomic,ct)==exactBefore &&
                await CleanAsync(promoter,ct) &&
                await PromoteAsync(promoter,A1,atomic,"fixture-promotion-rollback") is {Status:D6BStatus.Promoted} &&
                await ReadAsync(observe,A1,atomic,ct) is {State:"confirmed",Allocations:"confirmed,confirmed",Receipts:1} &&
                await CleanAsync(promoter,ct),"Полный rollback должен сохранить hold; лишь новая явная команда добивается COMMIT.");
            Console.WriteLine("Booking promotion D6B1: promotion loses after real PG resource wait across TTL; separately D6A Hold-first blocks promotion at native tenant gate and commits exactly one successor pair without reviving old receipt. " +
                "Missing receipt/one-sided pair fail deferred; failure after all writes rolls back, clean backend can explicitly promote.");

            return 0;

            async Task HeldAsync(NpgsqlConnection c,FixtureScope scope,D3Request r,TimeSpan? ttl=null)
                =>Require(await D6FixtureHoldWriter.HoldAsync(c,scope,r,ct,ttl) is {Outcome:D6Outcome.Held},"Нет исходного hold.");
            Task<D6BResult> PromoteAsync(NpgsqlConnection c,FixtureScope s,D3Request r,string key,
                Func<D6BPending,CancellationToken,Task>? pendingCallback=null)
                =>D6BFixturePromotionWriter.PromoteAsync(c,s,r,key,ct,pendingCallback);
        }
        catch(Exception ex) when(ex is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            var safe=ex switch {ProofFailure f=>f.Message,PostgresException p=>$"SQLSTATE {p.SqlState}",_=>ex.GetType().Name};
            Console.Error.WriteLine($"Booking promotion D6B1 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private sealed record Image(string State,string Allocations,long Receipts,DateTimeOffset? Expires,DateTimeOffset? PromotedAt,
        bool WithinTtl,string Facts);
    private static readonly Image Empty=new("","",0,null,null,false,"[null, null, null, null]");

    private static async Task<Image> ReadAsync(NpgsqlConnection c,FixtureScope s,D3Request request,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT COALESCE((SELECT state FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@id),''),
                   COALESCE((SELECT string_agg(state,',' ORDER BY kind) FROM migo_booking.allocation
                             WHERE tenant_id=@tenant AND booking_id=@id),''),
                   (SELECT count(*) FROM migo_d4_confirm.receipt WHERE tenant_id=@tenant AND booking_id=@id),
                   (SELECT expires_at FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@id),
                   (SELECT promoted_at FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@id),
                   COALESCE((SELECT promoted_at<expires_at FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@id),false),
                   jsonb_build_array(
                       (SELECT jsonb_agg(to_jsonb(b)-'state'-'allocation_state'-'expired_at'-'promoted_at'-'promotion_receipt_booking_id')
                         FROM migo_booking.booking b WHERE tenant_id=@tenant AND id=@id),
                       (SELECT jsonb_agg(to_jsonb(s) ORDER BY id) FROM migo_booking.booking_snapshot s WHERE tenant_id=@tenant AND booking_id=@id),
                       (SELECT jsonb_agg(to_jsonb(r) ORDER BY id) FROM migo_booking.snapshot_requirement r WHERE tenant_id=@tenant AND booking_id=@id),
                       (SELECT jsonb_agg(to_jsonb(a)-'state' ORDER BY id) FROM migo_booking.allocation a WHERE tenant_id=@tenant AND booking_id=@id)
                   )::text
            """,c);
        q.Parameters.AddWithValue("tenant",s.Tenant); q.Parameters.AddWithValue("id",request.Booking);
        await using var r=await q.ExecuteReaderAsync(ct);
        Require(await r.ReadAsync(ct),"Независимый снимок не получен.");
        return new(r.GetString(0),r.GetString(1),r.GetInt64(2),r.IsDBNull(3)?null:r.GetFieldValue<DateTimeOffset>(3),
            r.IsDBNull(4)?null:r.GetFieldValue<DateTimeOffset>(4),r.GetBoolean(5),r.GetString(6));
    }

    private static async Task VerifyOldHolderCannotPromoteAsync(NpgsqlConnection c,FixtureScope s,D3Request r,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await D6FixtureHoldWriter.BindAsync(c,tx,s.Tenant,ct);
        await D6FixtureHoldWriter.LockTenantAsync(c,tx,s.Tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,s.Tenant,[r.Court.Resource,r.Coach!.Value.Resource],ct);
        await using var q=new NpgsqlCommand("""
            UPDATE migo_booking.booking SET state='confirmed'
            WHERE tenant_id=@tenant AND id=@id AND state='held'
            """,c,tx);
        q.Parameters.AddWithValue("tenant",s.Tenant); q.Parameters.AddWithValue("id",r.Booking);
        try { await q.ExecuteNonQueryAsync(ct); }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege) { return; }
        throw new ProofFailure("D6A holder прошёл DML вместо точного отказа 42501.");
    }

    private static async Task InvalidCommitAsync(NpgsqlConnection c,FixtureScope s,D3Request r,bool full,string fk,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await D6FixtureHoldWriter.BindAsync(c,tx,s.Tenant,ct);
        await D6FixtureHoldWriter.LockTenantAsync(c,tx,s.Tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,s.Tenant,[r.Court.Resource,r.Coach!.Value.Resource],ct);
        await using var q=new NpgsqlCommand("""
            UPDATE migo_booking.booking SET state='confirmed' WHERE tenant_id=@tenant AND id=@booking;
            UPDATE migo_booking.allocation SET state='confirmed' WHERE tenant_id=@tenant AND booking_id=@booking AND (@full OR kind='court');
            INSERT INTO migo_d4_confirm.receipt(tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
            SELECT @tenant,'80000000-0000-0000-0000-000000000001','confirm_booking','fixture-raw-missing-half',
                decode(repeat('ab',32),'hex'),@venue,@booking,@snapshot WHERE NOT @full
            """,c,tx);
        q.Parameters.AddWithValue("tenant",s.Tenant); q.Parameters.AddWithValue("venue",s.Venue);
        q.Parameters.AddWithValue("booking",r.Booking); q.Parameters.AddWithValue("snapshot",r.Snapshot);
        q.Parameters.AddWithValue("full",full);
        Require(await q.ExecuteNonQueryAsync(ct)==3,"Нужно выполнить реальный DML до deferred failure.");
        try { await tx.CommitAsync(ct); }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.ForeignKeyViolation && ex.ConstraintName==fk) { return; }
        throw new ProofFailure("Записана неполная promotion или promotion без receipt.");
    }

    private static async Task WaitAsync(NpgsqlConnection c,int waiter,int blocker,int key,Task pending,CancellationToken ct,
        DateTimeOffset? expires=null)
    {
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            SELECT @blocker=ANY(pg_catalog.pg_blocking_pids(@waiter))
              AND EXISTS(SELECT FROM pg_catalog.pg_locks WHERE pid=@waiter AND locktype='advisory'
                        AND classid=@key::oid AND objsubid=2 AND NOT granted)
              AND EXISTS(SELECT FROM pg_catalog.pg_stat_activity WHERE pid=@waiter
                         AND xact_start<@until AND pg_catalog.clock_timestamp()<@until)
            """,c);
        q.Parameters.AddWithValue("blocker",blocker); q.Parameters.AddWithValue("waiter",waiter); q.Parameters.AddWithValue("key",key);
        q.Parameters.AddWithValue("until",expires??new DateTimeOffset(2050,1,1,0,0,0,TimeSpan.Zero));
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(budget.Token) is true) return;
            await Task.Delay(10,budget.Token); // Опрос actual pg_blocking_pids, не источник порядка.
        }
        throw new ProofFailure("Не наблюдалось фактическое ожидание PostgreSQL.");
    }

    private static async Task PastAsync(NpgsqlConnection c,DateTimeOffset at,CancellationToken ct)
    {
        while(await D6FixtureHoldWriter.ClockAsync(c,null,ct)<at)
            await Task.Delay(10,ct); // Источник момента — PG clock, не задержка.
    }

    private static async Task<long> RawVisibleAsync(NpgsqlConnection c,Guid tenant,Guid booking,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await D6FixtureHoldWriter.BindAsync(c,tx,tenant,ct);
        await using var q=new NpgsqlCommand("SELECT count(id) FROM migo_booking.booking WHERE id=@booking",c,tx);
        q.Parameters.AddWithValue("booking",booking);
        return (long)(await q.ExecuteScalarAsync(ct) ?? -1L);
    }

    private static async Task<bool> CleanAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT nullif(current_setting('migo.tenant_id',true),'') IS NULL",c);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task IdentityAsync(NpgsqlConnection c,string run,string role,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT session_user=@role AND current_user=session_user AND current_database()='migo_stand'
                AND current_setting('migo.stand_run',true)=@run AND current_setting('server_version_num')::int/10000=18
                AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL AND current_setting('listen_addresses')=''
            """,c);
        q.Parameters.AddWithValue("role",role); q.Parameters.AddWithValue("run",run);
        Require(await q.ExecuteScalarAsync(ct) is true,"Это не проверенный одноразовый PG18 Stand.");
    }

    private static NpgsqlDataSource Source(StandSocket socket,string role,string password)=>NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder { Host=socket.Path,Port=StandSocket.Port,Database=StandSocket.Database,
            Username=role,Password=password,SslMode=SslMode.Disable,Pooling=false,Enlist=false,Timeout=2,CommandTimeout=4,
            IncludeErrorDetail=false }.ConnectionString);

    private static D3Request Request(int id,int hour,Guid court,Guid? coach=null)=>
        new(Id(4,id),Id(5,id),Day.AddHours(hour),Day.AddHours(hour+1),new(court,Id(6,id*10),Id(7,id*10),0,1),
            coach is { } co ? new(co,Id(6,id*10+1),Id(7,id*10+1),2,0):null);
    private static Guid Id(int family,int n)=>Guid.Parse($"{family}0000000-0000-0000-0000-{n:D12}");
    private static void Require(bool condition,string message) { if(!condition) throw new ProofFailure(message); }
}
