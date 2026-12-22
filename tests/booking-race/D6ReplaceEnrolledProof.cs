using MiGO.Stand;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal static class D6ReplaceEnrolledProof
{
    private static readonly Guid A=Id(1,1),Venue1=Id(2,1),Venue2=Id(2,2),Account=Id(3,6),OriginalAdmission=Id(7,6);
    private static readonly Guid Old=Id(4,90),New=Id(4,91),Court2=Id(3,2),Coach=Id(3,3);

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected) return 2;
        var holdSecret=await Console.In.ReadLineAsync();
        var adminSecret=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(holdSecret)||!StandSocket.IsPassword(adminSecret)) return 2;
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var ct=limit.Token;
            await using var holding=Source(socket,"migo_d6_hold_a",holdSecret!);
            await using var bootstrap=Source(socket,"migo_bootstrap",adminSecret!);
            await using var actor=await holding.OpenConnectionAsync(ct);
            await using var observer=await bootstrap.OpenConnectionAsync(ct);
            await VerifyAsync(actor,socket.Run,"migo_d6_hold_a",ct);
            await VerifyAsync(observer,socket.Run,"migo_bootstrap",ct);
            Require(actor.ProcessID!=observer.ProcessID,"Ожидаются два независимых backend.");
            await using(var closed=new NpgsqlCommand("""
                SELECT NOT has_column_privilege(current_user,'migo_booking.booking','holder_account_id','SELECT,INSERT,UPDATE')
                    AND NOT has_column_privilege(current_user,'migo_booking.booking','holder_admission_id','SELECT,INSERT,UPDATE')
                    AND NOT has_column_privilege(current_user,'migo_booking.booking','holder_venue_id','SELECT,INSERT,UPDATE')
                """,actor))
                Require(await closed.ExecuteScalarAsync(ct) is true,"D6A actor получил доступ к новым holder фактам.");
            await using var q=new NpgsqlCommand("""
                SELECT b.state,b.expires_at<=clock_timestamp(),
                    b.holder_account_id=@account AND b.holder_admission_id=@admission AND b.holder_venue_id=@venue
                    AND b.current_snapshot_id=@snapshot,
                    (SELECT count(*) FROM migo_session_store.membership_admission m
                     WHERE (m.tenant_id,m.account_id,m.admission_id)=(b.tenant_id,b.holder_account_id,b.holder_admission_id)
                       AND m.revoked_at IS NOT NULL),
                    (SELECT count(*) FROM migo_booking.allocation a WHERE (a.tenant_id,a.booking_id)=(b.tenant_id,b.id)
                     AND a.state=@alloc_state)
                FROM migo_booking.booking b WHERE (b.tenant_id,b.id)=(@tenant,@old)
                """,observer);
            q.Parameters.AddWithValue("account",Account); q.Parameters.AddWithValue("admission",OriginalAdmission);
            q.Parameters.AddWithValue("venue",Venue1); q.Parameters.AddWithValue("snapshot",Id(5,90));
            q.Parameters.AddWithValue("tenant",A); q.Parameters.AddWithValue("old",Old);
            var state=q.Parameters.AddWithValue("alloc_state","held");
            await ExpectAsync("held");

            var from=new DateTimeOffset(2045,1,28,21,0,0,TimeSpan.Zero);
            var next=new D3Request(New,Id(5,91),from,from.AddHours(1),new(Court2,Id(6,910),Id(7,910),0,0),
                new(Coach,Id(6,911),Id(7,911),0,0));
            Require(await D6FixtureHoldWriter.HoldAsync(actor,new(A,Venue2),next,ct) is {Outcome:D6Outcome.Held,Expired:1,Attempts:2},
                "Прежний реальный D6A Hold не смог освободить enrolled пару отозванного держателя.");
            state.Value="released";
            await ExpectAsync("expired");
            await using var cleanNew=new NpgsqlCommand("""
                SELECT b.current_snapshot_id=@snapshot AND b.state='held'
                    AND b.holder_account_id IS NULL AND b.holder_admission_id IS NULL AND b.holder_venue_id IS NULL
                    AND (SELECT count(*) FROM migo_booking.allocation a
                         WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=
                               (b.tenant_id,b.id,b.current_snapshot_id,@venue) AND a.state='held')=2
                FROM migo_booking.booking b WHERE (b.tenant_id,b.id)=(@tenant,@new)
                """,observer);
            cleanNew.Parameters.AddWithValue("snapshot",next.Snapshot);
            cleanNew.Parameters.AddWithValue("venue",Venue2);
            cleanNew.Parameters.AddWithValue("tenant",A);
            cleanNew.Parameters.AddWithValue("new",New);
            Require(await cleanNew.ExecuteScalarAsync(ct) is true,"У замещающей пары не должно быть присвоенной идентичности старого holder.");
            Console.WriteLine("Booking holder D6B2: real legacy D6A writer with no holder-column access expires a revoked holder and acquires a new unbound pair; original holder history unchanged.");
            return 0;

            async Task ExpectAsync(string expected)
            {
                await using var rows=await q.ExecuteReaderAsync(ct);
                Require(await rows.ReadAsync(ct) && rows.GetString(0)==expected && rows.GetBoolean(1) &&
                    rows.GetBoolean(2) && rows.GetInt64(3)==1 && rows.GetInt64(4)==2,
                    "Нужен точный исходный snapshot, revoked admission, elapsed deadline и полный комплект.");
            }
        }
        catch(Exception ex) when(ex is NpgsqlException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            var safe=ex switch {ProofFailure f=>f.Message,PostgresException p=>$"SQLSTATE {p.SqlState}",_=>ex.GetType().Name};
            Console.Error.WriteLine($"Booking holder D6B2 replacement: {safe}");
            return 1;
        }
    }

    private static async Task VerifyAsync(NpgsqlConnection c,string run,string role,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT current_database()='migo_stand' AND session_user=@role AND current_user=session_user
                AND current_setting('migo.stand_run',true)=@run AND current_setting('server_version_num')::int/10000=18
                AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL AND current_setting('listen_addresses')=''
            """,c);
        q.Parameters.AddWithValue("role",role); q.Parameters.AddWithValue("run",run);
        Require(await q.ExecuteScalarAsync(ct)is true,"Нужен свой marked одноразовый PG18.");
    }

    private static NpgsqlDataSource Source(StandSocket socket,string role,string password)=>NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder {Host=socket.Path,Port=StandSocket.Port,Database=StandSocket.Database,Username=role,
            Password=password,SslMode=SslMode.Disable,Pooling=false,Enlist=false,Timeout=2,CommandTimeout=4,IncludeErrorDetail=false}.ConnectionString);
    private static Guid Id(int family,int index)=>Guid.Parse($"{family}0000000-0000-0000-0000-{index:D12}");
    private static void Require(bool assertion,string reason) { if(!assertion) throw new ProofFailure(reason); }
}
