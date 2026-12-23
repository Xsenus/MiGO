using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;

// This listener exists only in the disposable test executable. The API handler receives
// a verified assignment. Neither tenant nor venue is read from the submitted command.
internal static class TariffSiteProof
{
    private sealed record Assignment(int Tenant, int Venue, string Actor, Guid Run);

    internal static async Task Run(NpgsqlDataSource pool, NpgsqlConnection observer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var store = new ClubStore(pool);
        var assignments = new Dictionary<string,Assignment>();
        string Issue(int tenant, int venue, string actor, Guid run)
        {
            string handle = Guid.NewGuid().ToString("N");
            assignments.Add(handle,new(tenant,venue,actor,run));
            return handle;
        }
        var a1 = Issue(1,1,"owner",Guid.NewGuid());
        var a2 = Issue(1,2,"owner",Guid.NewGuid());
        var b = Issue(2,1,"owner",Guid.NewGuid());
        var clerk = Issue(1,2,"admin",assignments[a2].Run);
        var neighbor = Issue(1,1,"admin",assignments[a1].Run);
        var denied = Issue(2,1,"player",assignments[b].Run);
        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback,0));
        await using var app = builder.Build();
        app.MapPost("/tariffs", (HttpContext http, CancellationToken stop) =>
        {
            assignments.TryGetValue(http.Request.Headers["X-Fixture"].ToString(),out var access);
            return store.Tariffs(http,_ => access is null ? null :
                new TariffAccess(new ClubSite(access.Tenant,access.Venue),access.Actor,access.Run),stop);
        });
        await app.StartAsync(ct);
        var url = new Uri(app.Urls.Single());
        Require(url.Scheme=="http" && url.Host=="127.0.0.1" && url.Port>0,"loopback binding");
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy=false, AllowAutoRedirect=false })
            { BaseAddress=url, Timeout=TimeSpan.FromSeconds(8) };

        int? backend=null;
        async Task Clean()
        {
            await using var c=await pool.OpenConnectionAsync(ct);
            backend ??= c.ProcessID;
            Require(c.ProcessID==backend,"one pooled connection");
            await using var q=new NpgsqlCommand("""
                SELECT current_user='club_runtime' AND club.actor() IS NULL
                    AND nullif(current_setting('club.tenant',true),'') IS NULL
                    AND nullif(current_setting('club.venue',true),'') IS NULL
                    AND NOT EXISTS (SELECT FROM club.tariff_log)
                    AND NOT EXISTS (SELECT FROM club.tariff_sheet(1,2))
                """,c);
            Require(await q.ExecuteScalarAsync(ct) is true,"cleared context");
        }
        async Task<JsonElement> Send(string ticket, object request, int code=200, string? error=null)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post,"/tariffs") { Content=JsonContent.Create(request) };
            if (ticket.Length>0) post.Headers.Add("X-Fixture",ticket);
            using var response = await client.SendAsync(post,ct);
            Require((int)response.StatusCode==code,$"HTTP {(int)response.StatusCode}, expected {code}");
            var result=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (error is not null)
                Require(result.EnumerateObject().Count()==1 && result.GetProperty("error").GetString()==error,
                    "denied request leaked data");
            else
                Require(result.GetProperty("run").GetGuid()==assignments[ticket].Run &&
                    result.GetProperty("actor").GetString()==assignments[ticket].Actor,"wrong principal");
            await Clean();
            return result;
        }

        await Clean();
        var read = new { actor="owner",action="read" };
        var first=await Send(a1,read);
        var day=first.GetProperty("today").GetDateTime().AddDays(7).ToString("yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture);
        var key=Guid.NewGuid();
        object Add(string ticket,int revision,int price,int court=1) => new {
            actor=assignments[ticket].Actor, action="add",run=assignments[ticket].Run, revision,key,
            band=new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},start=16,end=18,court,price,coach=0 }
        };
        var ids = new Dictionary<string,Guid>();
        var offers = new Dictionary<string,int> { [a1]=123401, [a2]=123402, [b]=123403 };
        foreach (var (ticket,price) in offers)
        {
            var empty=await Send(ticket,read);
            Require(empty.GetProperty("revision").GetInt32()==1 &&
                empty.GetProperty("rules").GetArrayLength()==0,"foreign initial sheet");
            var changed=await Send(ticket,Add(ticket,1,price));
            Require(changed.GetProperty("saved").GetInt32()==2,"first version");
            ids[ticket]=changed.GetProperty("rules")[0].GetProperty("id").GetGuid();
        }
        Require(ids.Values.Distinct().Count()==3,"separate rule identities");
        foreach (var (ticket,price) in offers.Reverse())
        {
            var view=await Send(ticket,Add(ticket,1,price));
            var item=view.GetProperty("history").EnumerateArray().Single();
            Require(view.GetProperty("saved").GetInt32()==2 && view.GetProperty("revision").GetInt32()==2 &&
                item.GetProperty("id").GetGuid()==ids[ticket] &&
                item.GetProperty("band").GetProperty("price").GetInt32()==price &&
                view.GetProperty("rules")[0].GetProperty("band").GetProperty("price").GetInt32()==price,
                "same request key crossed sites");
        }
        // No service should silently fall back to the interactive site's assignment.
        await Send("",read,403,"denied");
        await Send("unknown",read,403,"denied");
        await Send(clerk,read,403,"denied");
        await Send(denied,read,403,"denied");
        await Send(a2,new { actor="owner",action="read",tenant=1,venue=1 },400,"invalid");
        await Send(a2,new { actor="owner",action="read",venue=1 },400,"invalid");
        await Send(a2,new { actor="owner",action="stop",run=assignments[a2].Run,revision=2,
            tenant=1,venue=1,key=Guid.NewGuid(),id=ids[a1] },400,"invalid");
        await Send(a2,Add(a1,1,offers[a1]),409,"reset");
        await Send(a2,new { actor="owner",action="read",run=assignments[b].Run },409,"reset");
        await Send(a2,Add(a2,1,offers[b]),400,"invalid");
        foreach (string foreign in new[] {a1,b})
            await Send(a2,new { actor="owner",action="stop",run=assignments[a2].Run,revision=2,
                key=Guid.NewGuid(),id=ids[foreign] },409,"stale");

        object Policy(int revision,bool grant) => new {
            actor="owner",action="policy",run=assignments[a2].Run,revision,key=Guid.NewGuid(),
            policy=new { adminEdit=grant,sameDay=false }
        };
        await Send(a2,Policy(2,true));
        var adminAdd=Add(clerk,3,119900,2);
        await Send(clerk,adminAdd);
        await Send(neighbor,Add(neighbor,2,119900,2),403,"denied");
        await Send(clerk,Policy(4,true),403,"denied");
        await Send(a2,Policy(4,false));
        await Send(clerk,adminAdd,403,"denied");
        await Send(a2,Policy(5,true));
        var renewed=await Send(clerk,adminAdd);
        Require(renewed.GetProperty("saved").GetInt32()==4 && renewed.GetProperty("revision").GetInt32()==6,
            "original receipt vs current revision");
        await CheckFailures(pool,observer,ct);
        await Clean();
        await CheckReceipt(pool,ct);
        await Clean();

        // A disabled membership must also suppress older receipts. Same role name on A1 is unaffected.
        await using (var disable=new NpgsqlCommand("""
            UPDATE club.access SET enabled=false WHERE tenant=1 AND venue=2 AND actor='admin'
            """,observer))
            Require(await disable.ExecuteNonQueryAsync(ct)==1,"one revoked membership");
        await Send(clerk,adminAdd,403,"denied");
        await Send(clerk,new { actor="admin",action="read" },403,"denied");
        await Send(neighbor,new { actor="admin",action="read" });

        // A2 is held. A1 and B must make progress. Then prove A2 itself waits for this
        // exact lock on the same backend before releasing it. No elapsed-time inference.
        await using (var hold=await observer.BeginTransactionAsync(ct))
        {
            await using (var gate=new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended('club:tariffs:1:2',0))",observer))
                await gate.ExecuteNonQueryAsync(ct);
            await Send(a1,read);
            await Send(b,read);
            var pending=Send(a2,read);
            try
            {
                await WaitForGate(observer,backend!.Value,pending,ct);
            }
            finally
            {
                await hold.RollbackAsync(ct);
                await pending;
            }
        }
        foreach (var ticket in new[] { a2,b,a1 })
        {
            var view=await Send(ticket,read);
            int revision=ticket==a2 ? 6 : 2;
            Require(view.GetProperty("revision").GetInt32()==revision &&
                view.GetProperty("history").GetArrayLength()==revision-1,"unexpected side effect");
        }
        // A2 repricing must preserve the terms for both other sites.
        var change=new { actor="owner",action="reprice",run=assignments[a2].Run,revision=6,
            key=Guid.NewGuid(),id=ids[a2],band=new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},
                start=16,end=18,court=1,price=229999,coach=0 } };
        var update=await Send(a2,change);
        var latest=update.GetProperty("history")[0];
        Require(latest.GetProperty("previous").GetProperty("price").GetInt32()==offers[a2] &&
            latest.GetProperty("band").GetProperty("price").GetInt32()==229999,"wrong old or new price");
        foreach (var other in new[]{b,a1})
        {
            var sheet=await Send(other,read);
            Require(sheet.GetProperty("revision").GetInt32()==2 &&
                sheet.GetProperty("rules")[0].GetProperty("band").GetProperty("price").GetInt32()==offers[other],
                "repricing changed another site");
        }
        await app.StopAsync(ct);
        Console.WriteLine("Tariff sites: A1/A2/B, one runtime PID, revocation, per-site locks, same key, history, FK and savepoint OK.");
    }

    private static void Require(bool ok,string reason)
    {
        if (!ok) throw new InvalidOperationException("Tariff sites: "+reason);
    }

    private static async Task WaitForGate(NpgsqlConnection observer,int pid,Task pending,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT FROM pg_locks waiter JOIN pg_locks holder USING (locktype,database,classid,objid,objsubid)
                WHERE holder.locktype='advisory' AND holder.pid=pg_backend_pid() AND holder.granted
                  AND waiter.pid=$1 AND NOT waiter.granted)
            """,observer);
        q.Parameters.AddWithValue(pid);
        while (await q.ExecuteScalarAsync(ct) is not true)
        {
            Require(!pending.IsCompleted,"A2 did not wait for its own gate");
            await Task.Delay(5,ct);
        }
    }

    private static async Task CheckReceipt(NpgsqlDataSource pool,CancellationToken ct)
    {
        await using var c=await pool.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await using var entry=new NpgsqlCommand("""
            SET LOCAL club.tenant='1';SET LOCAL club.venue='1';SET LOCAL club.actor='player';
            INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
            VALUES(1,1,gen_random_uuid(),'player',1,false,'2001-01-01 09:00Z','2001-01-01 10:00Z',
                120000,'confirmed','unpaid',1) RETURNING id
            """,c);
        var id=(Guid)(await entry.ExecuteScalarAsync(ct))!;
        await using var receipt=new NpgsqlCommand("""
            INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot,tariff_revision)
            SELECT 1,1,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),'book',id,version,to_jsonb(e),$2
            FROM club.entry e WHERE tenant=1 AND venue=1 AND id=$1
            """,c);
        receipt.Parameters.AddWithValue(id);
        receipt.Parameters.AddWithValue(6); // exists only at A2
        await tx.SaveAsync("quote",ct);
        try
        {
            await receipt.ExecuteNonQueryAsync(ct);
            throw new InvalidOperationException("Receipt referenced a foreign tariff.");
        }
        catch(PostgresException e) when (e.SqlState==PostgresErrorCodes.ForeignKeyViolation &&
            e.TableName=="receipt" && e.ConstraintName?.Contains("tariff_revision",StringComparison.Ordinal)==true) { }
        await tx.RollbackAsync("quote",ct);
        await using var admission=new NpgsqlCommand("SELECT club.scoped(1,1) AND club.authorize()",c);
        Require(await admission.ExecuteScalarAsync(ct) is true,"receipt scope lost");
        receipt.Parameters[1].Value=2;
        Require(await receipt.ExecuteNonQueryAsync(ct)==1,"own receipt failed");
        await tx.RollbackAsync(ct);
    }

    private static async Task CheckFailures(NpgsqlDataSource pool,NpgsqlConnection observer,CancellationToken ct)
    {
        await using var c=await pool.OpenConnectionAsync(ct);
        async Task<object?> Value(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,c);
            return await cmd.ExecuteScalarAsync(ct);
        }
        const string bind = "SET LOCAL club.tenant='1';SET LOCAL club.venue='2';SET LOCAL club.actor='owner'";
        const string foreignWrite = """
            INSERT INTO club.tariff_log(tenant,venue,revision,actor,request_id,fingerprint,action,admin_edit,same_day,rules)
            VALUES(2,1,3,'owner',gen_random_uuid(),decode(repeat('00',32),'hex'),'policy',true,true,'[]')
            """;
        foreach (bool savepoint in new[]{false,true})
        {
            await using var tx=await c.BeginTransactionAsync(ct);
            if (savepoint) await tx.SaveAsync("unbound",ct);
            await Value(bind);
            Require(await Value("SELECT club.authorize()") is true,"site authorization");
            Require(await Value("SELECT count(*) FROM club.tariff_log") is 6L,"own rows");
            Require(await Value("SELECT count(*) FROM club.tariff_sheet(1,1)") is 0L,"other branch");
            Require(await Value("SELECT count(*) FROM club.tariff_sheet(2,1)") is 0L,"other tenant");
            try
            {
                await Value(foreignWrite);
                throw new InvalidOperationException("Cross-site tariff write succeeded.");
            }
            catch(PostgresException e) when (e.SqlState==PostgresErrorCodes.InsufficientPrivilege) { }
            if (!savepoint)
            {
                await tx.RollbackAsync(ct);
                continue;
            }
            await tx.RollbackAsync("unbound",ct);
            Require(await Value("SELECT club.actor() IS NULL AND NOT EXISTS (SELECT FROM club.tariff_log)") is true,
                "after savepoint");
            await Value("SET LOCAL club.tenant='2';SET LOCAL club.venue='1';SET LOCAL club.actor='player'");
            Require(await Value("SELECT club.authorize()") is true,"rebound site");
            Require(await Value("SELECT count(*) FROM club.tariff_log") is 0L,"player history");
            Require(await Value("SELECT (items->0->'Band'->>'Price')::int FROM club.tariff_sheet(2,1)") is 123403,
                "player quote");
            await tx.CommitAsync(ct);
        }
        await using var check=new NpgsqlCommand("""
            SELECT count(*)=10 AND count(DISTINCT (tenant,venue))=3
                AND count(*) FILTER (WHERE revision=2)=3
                AND count(DISTINCT request_id) FILTER (WHERE revision=2)=1
                AND count(*) FILTER (WHERE revision>2 AND (tenant,venue)<>(1,2))=0
            FROM club.tariff_log
            """,observer);
        Require(await check.ExecuteScalarAsync(ct) is true,"independent database totals");
    }
}
