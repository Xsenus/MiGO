using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiGO.Api.Modules.Access;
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
    private sealed record Assignment(int Tenant, int Venue, string Actor, Guid Run, Guid Session, Guid View);

    internal static async Task Run(NpgsqlDataSource pool, NpgsqlConnection observer, NpgsqlConnection revoker)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var store = new ClubStore(pool);
        var assignments = new Dictionary<string,Assignment>();
        string Issue(int tenant, int venue, string actor, Guid run)
        {
            string handle = Guid.NewGuid().ToString("N");
            assignments.Add(handle,new(tenant,venue,actor,run,Guid.NewGuid(),Guid.NewGuid()));
            return handle;
        }
        var a1 = Issue(1,1,"owner",Guid.NewGuid());
        var a2 = Issue(1,2,"owner",Guid.NewGuid());
        var b = Issue(2,1,"owner",Guid.NewGuid());
        var clerk = Issue(1,2,"admin",assignments[a2].Run);
        var neighbor = Issue(1,1,"admin",assignments[a1].Run);
        var denied = Issue(2,1,"player",assignments[b].Run);
        async Task Register(Assignment access,int person=11)
        {
            foreach (var sql in new[]{
                """
                INSERT INTO club.staff_assignment(tenant,venue,actor,staff_id,display_name)
                VALUES($1,$2,$3,$4,'Сотрудник '||$1::int::text||'/'||$2::int::text)
                ON CONFLICT DO NOTHING
                """,
                """
                WITH credential AS (
                    INSERT INTO club.staff_identity(tenant,venue,identity_id,digest)
                    SELECT $1,$2,gen_random_uuid(),decode(replace(gen_random_uuid()::text||gen_random_uuid()::text,'-',''),'hex')
                    WHERE NOT EXISTS (SELECT FROM club.staff_account
                        WHERE (tenant,venue,actor,staff_id)=($1,$2,$3,$4))
                    RETURNING identity_id
                )
                INSERT INTO club.staff_account(tenant,venue,actor,staff_id,identity_id)
                SELECT $1,$2,$3,$4,identity_id FROM credential
                ON CONFLICT DO NOTHING
                """ })
            {
                await using var setup=new NpgsqlCommand(sql,observer);
                setup.Parameters.AddWithValue(access.Tenant);
                setup.Parameters.AddWithValue(access.Venue);
                setup.Parameters.AddWithValue(access.Actor);
                setup.Parameters.AddWithValue(person);
                await setup.ExecuteNonQueryAsync(ct);
            }
            await using var q=new NpgsqlCommand("""
                INSERT INTO club.tariff_session(session_id,tenant,venue,actor,staff_id,view_id,expires_at,may_edit)
                VALUES($1,$2,$3,$4,$6,$5,clock_timestamp()+interval '1 hour',true)
                """,observer);
            q.Parameters.AddWithValue(access.Session);
            q.Parameters.AddWithValue(access.Tenant);
            q.Parameters.AddWithValue(access.Venue);
            q.Parameters.AddWithValue(access.Actor);
            q.Parameters.AddWithValue(access.View);
            q.Parameters.AddWithValue(person);
            Require(await q.ExecuteNonQueryAsync(ct)==1,"session fixture");
        }
        foreach(var access in assignments.Values.Where(x=>x.Actor is "owner" or "admin"))
            await Register(access);
        await CoachPayProof.Run(observer,assignments[a1].Session,assignments[a1].View,ct);
        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback,0));
        await using var app = builder.Build();
        app.MapPost("/tariffs", (HttpContext http, CancellationToken stop) =>
        {
            assignments.TryGetValue(http.Request.Headers["X-Fixture"].ToString(),out var access);
            return store.Tariffs(http,_ => access is null ? null :
                new TariffAccess(new ClubSite(access.Tenant,access.Venue),access.Actor,access.Run,access.Session,access.View),stop);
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
                    AND nullif(current_setting('club.tariff_session',true),'') IS NULL
                    AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                    AND nullif(current_setting('migo.session_subject_id',true),'') IS NULL
                    AND NOT EXISTS (SELECT session_id FROM migo_session_store.verified_session)
                    AND NOT EXISTS (SELECT FROM migo_session_store.membership_admission)
                    AND NOT EXISTS (SELECT FROM migo_d2_scope.venue_admission)
                    AND NOT EXISTS (SELECT FROM migo_c1_read.venue_grant)
                    AND club.staff_id()=0 AND nullif(current_setting('club.author',true),'') IS NULL
                    AND NOT EXISTS (SELECT FROM club.staff_assignment)
                    AND NOT club.staff_session_ok(false)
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
        object Compare(string ticket,int revision,int court,int price) => new {
            actor=assignments[ticket].Actor, action="preview",compare=true,run=assignments[ticket].Run, revision,
            band=new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},start=16,end=18,court,price,coach=0 }
        };
        async Task CheckHours(string ticket,int revision,int court,int price)
        {
            var result=await Send(ticket,Compare(ticket,revision,court,price));
            var proposed=new { court=price,coach=0,total=price };
            Require(JsonElement.DeepEquals(result,JsonSerializer.SerializeToElement(new {
                actor=assignments[ticket].Actor,run=assignments[ticket].Run,revision,today=first.GetProperty("today"),
                conflict=(object?)null,prices=new[] {
                    new { row=1,start=16,end=17,current=new { court=120000,coach=80000,total=200000 },proposed },
                    new { row=1,start=17,end=18,current=new { court=180000,coach=80000,total=260000 },proposed }
                }
            })),"wrong single draft comparison or leaked plan");
        }
        var offers = new Dictionary<string,int> { [a1]=123401, [a2]=123402, [b]=123403 };
        foreach (var (ticket,price) in offers)
        {
            var empty=await Send(ticket,read);
            Require(empty.GetProperty("revision").GetInt32()==1 &&
                empty.GetProperty("rules").GetArrayLength()==0,"foreign initial sheet");
            await CheckHours(ticket,1,1,price);
            Require(JsonElement.DeepEquals(empty,await Send(ticket,read)),"preview wrote a tariff");
            var changed=await Send(ticket,Add(ticket,1,price));
            Require(changed.GetProperty("saved").GetInt32()==2,"first version");
            ids[ticket]=changed.GetProperty("rules")[0].GetProperty("id").GetGuid();
        }
        Require(ids.Values.Distinct().Count()==3,"separate rule identities");
        var partitions = new HashSet<Guid>();
        foreach (var ticket in offers.Keys)
        {
            var before=await Send(ticket,read);
            var tariffPartition=before.GetProperty("tariffPartition").GetGuid();
            Require(tariffPartition!=Guid.Empty && partitions.Add(tariffPartition),"shared tariff tab scope");
            var run=assignments[ticket].Run;
            var check=new { actor="owner",action="lookup",run,key,revision=1,lookup="add" };
            Require(JsonElement.DeepEquals(await Send(ticket,check),JsonSerializer.SerializeToElement(new {
                actor="owner",run,tariffPartition,key,lookup="add",saved=2,revision=2
            })),"wrong tariff receipt or excess fields");
            await Send("",check,403,"denied");
            await Send(ticket,check with { run=Guid.NewGuid() },409,"reset");
            await Send(ticket,check with { lookup="stop" },400,"invalid");
            await Send(ticket,check with { revision=2 },400,"invalid");
            await Send(ticket,check with { action="read" },400,"invalid");
            var miss=await Send(ticket,check with { key=Guid.NewGuid() });
            Require(miss.GetProperty("saved").ValueKind==JsonValueKind.Null,"phantom tariff receipt");
            Require(JsonElement.DeepEquals(before,await Send(ticket,read)),"lookup changed tariff journal");
        }
        object Finish(string ticket, string source, bool write=false) => new {
            actor=assignments[ticket].Actor, action=write ? "stop" : "preview", run=assignments[ticket].Run,
            revision=2, id=ids[source], stopFrom=day, key=write ? Guid.NewGuid() : (Guid?)null,
            original=new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},start=16,end=18,court=1,
                price=offers[source],coach=0 }
        };
        foreach (var ticket in offers.Keys)
        {
            var beforeStop=await Send(ticket,read);
            var preview=await Send(ticket,Finish(ticket,ticket));
            var hours=preview.GetProperty("prices");
            Require(preview.GetProperty("effective").GetString()==day &&
                preview.GetProperty("retained").ValueKind==JsonValueKind.Null && hours.GetArrayLength()==2 &&
                hours[0].GetProperty("current").GetProperty("total").GetInt32()==offers[ticket] &&
                hours[0].GetProperty("proposed").GetProperty("total").GetInt32()==200000 &&
                hours[1].GetProperty("proposed").GetProperty("total").GetInt32()==260000,
                "wrong stop preview at tariff boundary");
            foreach (var foreign in offers.Keys.Where(other=>other!=ticket))
            {
                await Send(ticket,Finish(ticket,foreign),409,"stale");
                await Send(ticket,Finish(ticket,foreign,true),409,"stale");
            }
            Require(JsonElement.DeepEquals(beforeStop,await Send(ticket,read)),"stop preview or foreign write changed plan");
        }
        await Send(clerk,Finish(clerk,a2),403,"denied");
        await Send(clerk,Finish(clerk,a2,true),403,"denied");
        object History(string ticket,int revision,int through) => new {
            actor=assignments[ticket].Actor, action="history", run=assignments[ticket].Run,
            revision,historyThrough=through
        };
        foreach (var (ticket,price) in offers.Reverse())
        {
            var view=await Send(ticket,Add(ticket,1,price));
            var item=view.GetProperty("history").EnumerateArray().Single();
            var history=await Send(ticket,History(ticket,2,2));
            Require(JsonElement.DeepEquals(history.GetProperty("history"),view.GetProperty("history")) &&
                history.GetProperty("historyThrough").GetInt32()==2 && history.EnumerateObject().Count()==5,
                "history crossed sites or returned unrelated plan fields");
            Require(view.GetProperty("saved").GetInt32()==2 && view.GetProperty("revision").GetInt32()==2 &&
                item.GetProperty("author").GetString()==$"Сотрудник {assignments[ticket].Tenant}/{assignments[ticket].Venue}" &&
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
        await Send(a2,History(b,2,2),409,"reset");
        await Send(a2,Compare(b,2,2,123403),409,"reset");
        await Send(a1,Compare(a1,1,2,123401),409,"stale");
        await Send(clerk,Compare(clerk,2,2,119900),403,"denied");
        await Send(a2,new { actor="owner",action="read",run=assignments[b].Run },409,"reset");
        await Send(a2,Add(a2,1,offers[b]),400,"invalid");
        foreach (string foreign in new[] {a1,b})
            await Send(a2,new { actor="owner",action="stop",run=assignments[a2].Run,revision=2,
                key=Guid.NewGuid(),id=ids[foreign] },409,"stale");

        var groupedKey=Guid.NewGuid();
        object Group(string ticket,int court,int end,bool preview=false,int revision=3) => new {
            actor=assignments[ticket].Actor,action=preview ? "preview" : "add",run=assignments[ticket].Run,revision,
            key=preview ? (Guid?)null : groupedKey,
            bands=new[] {
                new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},start=9,end=12,court,price=92000,coach=0 },
                new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},start=12,end,court,price=115500,coach=30000 }
            }
        };
        object Policy(int revision,bool grant) => new {
            actor="owner",action="policy",run=assignments[a2].Run,revision,key=Guid.NewGuid(),
            policy=new { adminEdit=grant,sameDay=false }
        };
        await Send(a2,Policy(2,true));
        await CheckHours(clerk,3,2,119900);
        await Send(neighbor,Compare(neighbor,2,2,119900),403,"denied");
        Require((await Send(clerk,Group(clerk,1,17,true))).GetProperty("conflict").GetProperty("row").GetInt32()==2,
            "granted admin cannot preview this venue");
        await Send(neighbor,Group(neighbor,1,17,true,2),403,"denied");
        var adminAdd=Add(clerk,3,119900,2);
        await Send(clerk,adminAdd);
        await Send(neighbor,Add(neighbor,2,119900,2),403,"denied");
        await Send(clerk,Policy(4,true),403,"denied");
        await Send(a2,Policy(4,false));
        await Send(clerk,Compare(clerk,5,3,119900),403,"denied");
        await CheckHours(b,2,2,123403);
        await CheckHours(a1,2,2,123401);
        var collision=await Send(a2,Compare(a2,5,2,123402));
        Require(!collision.TryGetProperty("prices",out _) && collision.GetProperty("conflict").GetProperty("row").GetInt32()==1,
            "another venue's court price leaked through the overlap");
        Console.WriteLine("D2 hourly preview: single draft, two prices, two clubs and three sites. Grant, overlap and revoke OK.");
        await Send(clerk,History(clerk,4,2),409,"stale");
        Require((await Send(clerk,History(clerk,5,2))).GetProperty("history")[0]
            .GetProperty("id").GetGuid()==ids[a2],"read-only admin could not inspect original price");
        await Send(clerk,Group(clerk,1,17,true,5),403,"denied");
        await Send(clerk,adminAdd,403,"denied");
        await Send(a2,Policy(5,true));
        var renewed=await Send(clerk,adminAdd);
        Require(renewed.GetProperty("saved").GetInt32()==4 && renewed.GetProperty("revision").GetInt32()==6,
            "original receipt vs current revision");
        await CheckFailures(pool,observer,assignments[a2],ct);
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
        await Send(clerk,History(clerk,6,2),403,"denied");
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
        var snapshots=new Dictionary<string,JsonElement>();
        foreach(var handle in new[]{a1,a2,b})
            snapshots.Add(handle,(await Send(handle,read)).GetProperty("history"));
        var prior=new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},
            start=16,end=18,court=1,price=offers[a2],coach=0 };
        var proposal=new { actor="owner",action="preview",run=assignments[a2].Run,revision=6,
            id=ids[a2],original=prior,band=prior with { start=17,end=19,court=3,price=229999 } };
        foreach (var other in new[]{b,a1})
        {
            await Send(a2,proposal with { id=ids[other] },409,"stale");
            await Send(a2,proposal with { run=assignments[other].Run },409,"reset");
        }
        var termsConflict=await Send(a2,proposal with { band=proposal.band with { court=2 } });
        Require(termsConflict.GetProperty("conflict").GetProperty("court").GetInt32()==2,"missing local conflict");
        var checkedRate=await Send(a2,proposal);
        Require(checkedRate.GetProperty("conflict").ValueKind==JsonValueKind.Null &&
            checkedRate.GetProperty("retained").ValueKind==JsonValueKind.Null &&
            JsonElement.DeepEquals((await Send(a2,read)).GetProperty("history"),snapshots[a2]),"preview changed history");
        var change=new { proposal.actor,action="reprice",proposal.run,proposal.revision,
            key=Guid.NewGuid(),proposal.id,proposal.original,proposal.band };
        await Send(a2,change with { id=ids[b] },409,"stale");
        var update=await Send(a2,change);
        var latest=update.GetProperty("history")[0];
        Require(latest.GetProperty("previous").GetProperty("price").GetInt32()==offers[a2] &&
            latest.GetProperty("band").GetProperty("price").GetInt32()==229999 &&
            JsonElement.DeepEquals(latest.GetProperty("previous"),checkedRate.GetProperty("original")) &&
            JsonElement.DeepEquals(latest.GetProperty("band"),checkedRate.GetProperty("band")),"wrong old or new terms");
        Console.WriteLine("D2 tariff replacement: three sites, foreign targets refused, one revision with both terms.");
        foreach (var other in new[]{b,a1})
        {
            var sheet=await Send(other,read);
            Require(sheet.GetProperty("revision").GetInt32()==2 &&
                sheet.GetProperty("rules")[0].GetProperty("band").GetProperty("price").GetInt32()==offers[other],
                "repricing changed another site");
            Require(JsonElement.DeepEquals(sheet.GetProperty("history"),snapshots[other]),
                "repricing changed another site's history");
        }
        var changedHistory=update.GetProperty("history");
        Require(changedHistory.GetArrayLength()==snapshots[a2].GetArrayLength()+1 &&
            latest.GetProperty("id").GetGuid()==ids[a2] && latest.GetProperty("revision").GetInt32()==7,
            "missing A2 history entry");
        for(int i=0;i<snapshots[a2].GetArrayLength();i++)
            Require(JsonElement.DeepEquals(changedHistory[i+1],snapshots[a2][i]),"A2 history rewritten");
        // A valid request envelope alone does not establish a session or authorize a different venue.
        string Substitute(string identity,Guid handle)
        {
            var ticket=Guid.NewGuid().ToString("N");
            assignments.Add(ticket,assignments[identity] with { Session=handle });
            return ticket;
        }
        foreach(var wrong in new[]{Guid.Empty,Guid.NewGuid(),assignments[a1].Session,assignments[b].Session,
            assignments[clerk].Session})
            await Send(Substitute(a2,wrong),read,403,"denied");
        await Send(a2,new { actor="owner",action="read",session=Guid.NewGuid() },400,"invalid");

        async Task UpdateSession(string ticket,string fields)
        {
            await using var q=new NpgsqlCommand("UPDATE club.tariff_session SET "+fields+" WHERE session_id=$1",observer);
            q.Parameters.AddWithValue(assignments[ticket].Session);
            Require(await q.ExecuteNonQueryAsync(ct)==1,"one session must change");
        }
        var limited=Issue(1,2,"owner",assignments[a2].Run);
        await Register(assignments[limited]);
        var original=await Send(limited,change);
        async Task DeviceFact(string ticket,string sql)
        {
            await using var q=new NpgsqlCommand(sql,observer);
            q.Parameters.AddWithValue(assignments[ticket].Session);
            Require(await q.ExecuteNonQueryAsync(ct)==1,"one D2 fact");
        }

        // Inspect the exact lock wait, then sign out the other device before releasing the retry.
        var secondDevice=Issue(1,2,"owner",assignments[a2].Run);
        await Register(assignments[secondDevice]);
        await Send(secondDevice,read);
        await using(var hold=await observer.BeginTransactionAsync(ct))
        {
            await using(var gate=new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended('club:tariffs:1:2',0))",observer))
                await gate.ExecuteNonQueryAsync(ct);
            var pending=Send(limited,change);
            await WaitForGate(observer,backend!.Value,pending,ct);
            await UpdateSession(secondDevice,"revoked_at=clock_timestamp()");
            await hold.CommitAsync(ct);
            Require(JsonElement.DeepEquals(await pending,original),"other device changed replay");
        }
        await Send(secondDevice,change,403,"denied");
        await Send(secondDevice,History(secondDevice,7,2),403,"denied");
        await using(var check=new NpgsqlCommand("""
            SELECT a.account_id=b.account_id AND a.admission_id=b.admission_id AND a.session_id<>b.session_id
              AND a.revoked_at IS NULL AND b.revoked_at IS NOT NULL
              AND (SELECT count(*)=7 FROM club.tariff_log WHERE tenant=1 AND venue=2)
            FROM migo_session_store.verified_session a,migo_session_store.verified_session b
            WHERE a.handle=$1 AND b.handle=$2
            """,observer))
        {
            check.Parameters.AddWithValue(assignments[limited].Session);
            check.Parameters.AddWithValue(assignments[secondDevice].Session);
            Require(await check.ExecuteScalarAsync(ct) is true,"device link or duplicate revision");
        }
        Console.WriteLine("D2: observed device 1 waiting, signed out device 2, exact reply with no new row, device 2 denied.");

        // The local session, assignment and club.access stay valid in every case below.
        // None of them can replace a missing joined D2 fact, even for an old receipt.
        var isolated=Issue(1,2,"owner",assignments[a2].Run);
        await Register(assignments[isolated],13);
        await Send(isolated,read);
        await DeviceFact(isolated,"""
            UPDATE migo_c1_read.tenant_state SET enabled=false,revision=revision+1
            WHERE tenant_id=(SELECT tenant_id FROM migo_session_store.verified_session WHERE handle=$1)
            """);
        await Send(isolated,read,403,"denied");
        await Send(a1,read,403,"denied");
        await Send(b,read);
        await DeviceFact(isolated,"""
            UPDATE migo_c1_read.tenant_state SET enabled=true,revision=revision+1
            WHERE tenant_id=(SELECT tenant_id FROM migo_session_store.verified_session WHERE handle=$1)
            """);
        await DeviceFact(isolated,"""
            UPDATE migo_c1_read.venue_grant SET active=false,revision=revision+1
            WHERE account_id=(SELECT account_id FROM migo_session_store.verified_session WHERE handle=$1)
            """);
        await Send(isolated,read,403,"denied");
        await Send(a2,read);
        await DeviceFact(isolated,"""
            UPDATE migo_c1_read.venue_grant SET active=true,revision=revision+1
            WHERE account_id=(SELECT account_id FROM migo_session_store.verified_session WHERE handle=$1)
            """);
        await Send(isolated,read);
        await DeviceFact(isolated,"""
            UPDATE migo_session_store.membership_admission SET revoked_at=clock_timestamp()
            WHERE account_id=(SELECT account_id FROM migo_session_store.verified_session WHERE handle=$1)
            """);
        await Send(isolated,read,403,"denied");
        var noMembership=Issue(1,2,"owner",assignments[a2].Run);
        await Register(assignments[noMembership],13);
        await Send(noMembership,read,403,"denied");
        await DeviceFact(isolated,"""
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id)
            SELECT tenant_id,account_id FROM migo_session_store.verified_session WHERE handle=$1
            """);
        var renewedDevice=Issue(1,2,"owner",assignments[a2].Run);
        await Register(assignments[renewedDevice],13);
        await Send(renewedDevice,read,403,"denied"); // new membership without a venue
        await DeviceFact(renewedDevice,"""
            INSERT INTO migo_d2_scope.venue_admission
            SELECT s.tenant_id,s.account_id,s.admission_id,g.venue_id FROM migo_session_store.verified_session s
            JOIN migo_c1_read.venue_grant g USING(tenant_id,account_id) WHERE s.handle=$1
            """);
        await Send(renewedDevice,read);
        await Send(isolated,read,403,"denied");
        await Send(noMembership,read,403,"denied");
        Console.WriteLine("D2: disabled tenant, inactive grant, absent and renewed admission with independent venue grant OK.");

        var revoked=Issue(1,2,"owner",assignments[a2].Run);
        await Register(assignments[revoked]);
        Require(JsonElement.DeepEquals(await Send(revoked,change),original),"re-login changed receipt");
        await using(var hold=await observer.BeginTransactionAsync(ct))
        {
            await using(var gate=new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended('club:tariffs:1:2',0))",observer))
                await gate.ExecuteNonQueryAsync(ct);
            var pending=Send(revoked,change,403,"denied");
            await WaitForGate(observer,backend!.Value,pending,ct);
            await DeviceFact(revoked,"UPDATE migo_session_store.verified_session SET revoked_at=clock_timestamp() WHERE handle=$1");
            await hold.CommitAsync(ct);
            await pending;
        }
        await Send(revoked,read,403,"denied");
        await Send(revoked,Policy(7,false),403,"denied");
        Require(JsonElement.DeepEquals(await Send(limited,change),original),"revocation crossed devices");
        await UpdateSession(limited,"may_edit=false");
        var viewOnly=await Send(limited,read);
        Require(!viewOnly.GetProperty("canEdit").GetBoolean() &&
            JsonElement.DeepEquals(viewOnly.GetProperty("history"),changedHistory),"read-only session");
        await Send(limited,change,403,"denied");
        await Send(limited,Policy(7,false),403,"denied");
        await Send(limited,Group(limited,1,17,true,7),403,"denied");
        await UpdateSession(limited,"revoked_at=clock_timestamp()");
        await Send(limited,read,403,"denied");

        await using(var enable=new NpgsqlCommand("""
            UPDATE club.access SET enabled=true WHERE tenant=1 AND venue=2 AND actor='admin'
            """,observer))
            Require(await enable.ExecuteNonQueryAsync(ct)==1,"one restored membership");
        await Send(clerk,new { actor="admin",action="read" },403,"denied");
        var replacement=Issue(1,2,"admin",assignments[a2].Run);
        await Register(assignments[replacement]);
        await Send(replacement,new { actor="admin",action="read" });

        // Observe the blocked backend, then commit a change before it can read the fresh session.
        foreach(var fields in new[]{"suspend","revoked_at=clock_timestamp()","may_edit=false",
            "starts_at=clock_timestamp()-interval '1 hour',expires_at=clock_timestamp()"})
        {
            var waiting=Issue(1,2,"owner",assignments[a2].Run);
            await Register(assignments[waiting],fields=="suspend" ? 12 : 11);
            await Send(waiting,read);
            await using var hold=await observer.BeginTransactionAsync(ct);
            await using(var gate=new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended('club:tariffs:1:2',0))",observer))
                await gate.ExecuteNonQueryAsync(ct);
            var pending=Send(waiting,Policy(7,false),403,"denied");
            await WaitForGate(observer,backend!.Value,pending,ct);
            if (fields=="suspend")
            {
                await using var suspend=new NpgsqlCommand("""
                    UPDATE club.staff_assignment SET enabled=false WHERE tenant=1 AND venue=2 AND actor='owner' AND staff_id=12;
                    UPDATE club.staff_assignment SET enabled=true WHERE tenant=1 AND venue=2 AND actor='owner' AND staff_id=12
                    """,observer);
                Require(await suspend.ExecuteNonQueryAsync(ct)==2,"suspend and restore assignment");
            }
            else await UpdateSession(waiting,fields);
            await hold.CommitAsync(ct);
            await pending;
            await Send(waiting,change,403,"denied");
            var after=await Send(a2,read);
            Require(after.GetProperty("revision").GetInt32()==7 &&
                JsonElement.DeepEquals(after.GetProperty("history"),changedHistory),"denied session mutated history");
        }
        Console.WriteLine("Staff sessions: wrong role, site, club, read-only, re-admission, queued expiry and revoke OK.");
        // Test-only AFTER INSERT barrier. The price is already staged, not committed.
        // Confirm that PostgreSQL sees the session as current while blocked, then let its clock expire.
        await using(var setup=new NpgsqlCommand("""
            CREATE FUNCTION club.after_tariff_fixture() RETURNS trigger LANGUAGE plpgsql
            SET search_path = pg_catalog AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(78185493);
                RETURN NEW;
            END $$;
            CREATE TRIGGER after_tariff_fixture AFTER INSERT ON club.tariff_log
                FOR EACH ROW WHEN (NEW.tenant=1 AND NEW.venue=2)
                EXECUTE FUNCTION club.after_tariff_fixture()
            """,observer))
            await setup.ExecuteNonQueryAsync(ct);
        foreach (bool durable in new[]{false,true})
        {
            var brief=Issue(1,2,"owner",assignments[a2].Run);
            await Register(assignments[brief]);
            if (durable)
                await DeviceFact(brief,"""
                    UPDATE migo_session_store.verified_session SET expires_at=clock_timestamp()+interval '1 second'
                    WHERE handle=$1
                    """);
            else await UpdateSession(brief,"expires_at=clock_timestamp()+interval '1 second'");
            await using(var hold=await observer.BeginTransactionAsync(ct))
            {
                await using(var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(78185493)",observer))
                    await gate.ExecuteNonQueryAsync(ct);
                var pending=Send(brief,Policy(7,false),403,"denied");
                await WaitForGate(observer,backend!.Value,pending,ct);
                await using var passed=new NpgsqlCommand(
                    durable
                        ? "SELECT clock_timestamp()>=expires_at FROM migo_session_store.verified_session WHERE handle=$1"
                        : "SELECT clock_timestamp()>=expires_at FROM club.tariff_session WHERE session_id=$1",observer);
                passed.Parameters.AddWithValue(assignments[brief].Session);
                Require(await passed.ExecuteScalarAsync(ct) is false,"must still be current at AFTER INSERT");
                while(await passed.ExecuteScalarAsync(ct) is false) await Task.Delay(10,ct);
                await hold.RollbackAsync(ct);
                await pending;
            }
            await using(var verify=new NpgsqlCommand("""
                SELECT count(*)=7 AND max(revision)=7 FROM club.tariff_log WHERE tenant=1 AND venue=2
                """,observer))
                Require(await verify.ExecuteScalarAsync(ct) is true,"expired tariff escaped rollback");
            Require(JsonElement.DeepEquals((await Send(a2,read)).GetProperty("history"),changedHistory),
                "expiry changed A2 history");
            Console.WriteLine((durable ? "D2" : "Staff")+" session expired after observed INSERT, no revision or receipt committed.");
        }

        // Shared price and request key, same revision, different courts in A1 and B.
        var common=Guid.NewGuid();
        object EqualPrice(string ticket,int court) => new {
            actor="owner",action="add",run=assignments[ticket].Run,revision=2,key=common,
            band=new { from=day,through=day,days=new[]{1,2,3,4,5,6,7},start=16,end=18,court,price=147777,coach=0 }
        };
        var accepted=new Dictionary<string,JsonElement>();
        foreach(var (site,court) in new[]{(a1,2),(b,3)})
        {
            var result=await Send(site,EqualPrice(site,court));
            var record=result.GetProperty("history")[0];
            accepted.Add(site,result);
            Require(record.GetProperty("author").GetString()==$"Сотрудник {assignments[site].Tenant}/{assignments[site].Venue}" &&
                JsonElement.DeepEquals(record.GetProperty("band"),result.GetProperty("rules").EnumerateArray()
                    .Single(r=>r.GetProperty("id").GetGuid()==record.GetProperty("id").GetGuid()).GetProperty("band")),
                "equal price author or component mismatch");
            Require(result.GetProperty("saved").GetInt32()==3 &&
                record.GetProperty("band").GetProperty("court").GetInt32()==court,"equal price wrong court");
        }
        Require(accepted[a1].GetProperty("history")[0].GetProperty("id").GetGuid()!=
            accepted[b].GetProperty("history")[0].GetProperty("id").GetGuid(),"equal price IDs crossed sites");
        foreach(var (site,court) in new[]{(b,3),(a1,2)})
        {
            await Send(site,EqualPrice(site,5-court),400,"invalid");
            var result=await Send(site,EqualPrice(site,court));
            var history=result.GetProperty("history");
            Require(result.GetProperty("saved").GetInt32()==3 && result.GetProperty("revision").GetInt32()==3 &&
                history.GetArrayLength()==2 &&
                JsonElement.DeepEquals(history,accepted[site].GetProperty("history")) &&
                JsonElement.DeepEquals(result.GetProperty("rules"),accepted[site].GetProperty("rules")) &&
                history[0].GetProperty("band").GetProperty("price").GetInt32()==147777 &&
                history[0].GetProperty("band").GetProperty("court").GetInt32()==court &&
                JsonElement.DeepEquals(history[1],snapshots[site][0]),"equal price crossed histories");
        }
        Require(JsonElement.DeepEquals((await Send(a2,read)).GetProperty("history"),changedHistory),"A2 journal changed");
        Console.WriteLine("Equal amounts: A1/B v3, same key, 147777 on courts 2 and 3. Swapped courts rejected, exact replay and A2 history verified.");
        var grouped=new Dictionary<string,JsonElement>();
        foreach (var (ticket,court) in new[]{(a1,2),(b,3)})
        {
            // Only the second interval collides with that venue's 16–18 tariff.
            await Send(ticket,Group(ticket==a1 ? b : a1,court,17,true),409,"reset");
            var check=await Send(ticket,Group(ticket,court,17,true));
            Require(JsonElement.DeepEquals(check,JsonSerializer.SerializeToElement(new {
                run=assignments[ticket].Run,actor="owner",revision=3,today=first.GetProperty("today"),
                conflict=new {row=2,date=day,court,start=16,end=17,ruleStart=16,ruleEnd=18} })),
                "wrong conflict for this venue");
            Require((await Send(ticket,Group(ticket,5-court,17,true))).GetProperty("conflict").ValueKind
                ==JsonValueKind.Null,"conflict from another club");
            Require(JsonElement.DeepEquals((await Send(ticket,read)).GetProperty("history"),
                accepted[ticket].GetProperty("history")),"preview changed history");
            await Send(ticket,Group(ticket,court,17),409,"overlap");
            Require(JsonElement.DeepEquals((await Send(ticket,read)).GetProperty("rules"),
                accepted[ticket].GetProperty("rules")),"first interval escaped a refusal");
            var result=await Send(ticket,Group(ticket,court,16));
            await Send(ticket,Group(ticket,court,16,true),409,"stale");
            var additions=result.GetProperty("history")[0].GetProperty("added");
            Require(result.GetProperty("saved").GetInt32()==4 && additions.GetArrayLength()==2 &&
                additions.EnumerateArray().All(r=>r.GetProperty("band").GetProperty("court").GetInt32()==court) &&
                JsonElement.DeepEquals(additions[0],result.GetProperty("rules")[2]) &&
                JsonElement.DeepEquals(additions[1],result.GetProperty("rules")[3]),"wrong grouped history");
            grouped.Add(ticket,result);
        }
        foreach (var (ticket,court) in new[]{(b,3),(a1,2)})
        {
            await Send(ticket,Group(ticket,5-court,16),400,"invalid");
            Require(JsonElement.DeepEquals(await Send(ticket,Group(ticket,court,16)),grouped[ticket]),
                "grouped reply crossed clubs");
        }
        Require(JsonElement.DeepEquals((await Send(a2,read)).GetProperty("history"),changedHistory),"group crossed venues");
        Console.WriteLine("D2 grouped rates: preview isolated by club, same key in two clubs, last conflict rolls back both, A2 unchanged.");
        // After the HTTP writer has staged a new revision, a D2-only revoke
        // must wait for that exact transaction even though it ignores the local gate.
        var last=Policy(7,false);
        await using(var hold=await observer.BeginTransactionAsync(ct))
        {
            await revoker.OpenAsync(ct);
            await using(var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(78185493)",observer))
                await gate.ExecuteNonQueryAsync(ct);
            var pending=Send(a2,last);
            await WaitForGate(observer,backend!.Value,pending,ct);
            await using var revoke=new NpgsqlCommand("""
                UPDATE migo_session_store.verified_session SET revoked_at=clock_timestamp()
                WHERE handle=$1 AND revoked_at IS NULL
                """,revoker);
            revoke.Parameters.AddWithValue(assignments[a2].Session);
            var closing=revoke.ExecuteNonQueryAsync(ct);
            await using var blocked=new NpgsqlCommand("SELECT $1=ANY(pg_blocking_pids($2))",observer);
            blocked.Parameters.AddWithValue(backend.Value);
            blocked.Parameters.AddWithValue(revoker.ProcessID);
            while(await blocked.ExecuteScalarAsync(ct) is not true)
            {
                Require(!pending.IsCompleted && !closing.IsCompleted,"D2 revoke did not wait for writer");
                await Task.Delay(5,ct);
            }
            await hold.CommitAsync(ct);
            Require((await pending).GetProperty("saved").GetInt32()==8 && await closing==1,"D2 write before revoke");
        }
        await Send(a2,last,403,"denied");
        var fresh=Issue(1,2,"owner",assignments[a2].Run);
        await Register(assignments[fresh]);
        var receipt=await Send(fresh,last);
        Require(receipt.GetProperty("saved").GetInt32()==8 && receipt.GetProperty("revision").GetInt32()==8
            && receipt.GetProperty("history").GetArrayLength()==7,"D2 write lost or repeated");
        Console.WriteLine("D2: observed revoker blocked by HTTP writer, one commit, old device denied, new session replayed.");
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

    private static async Task CheckVenueQuery(NpgsqlConnection c,CancellationToken ct)
    {
        await using var txScope=new NpgsqlCommand("""
            SELECT set_config('migo.tenant_id',tenant_id::text,true),set_config('migo.session_subject_id',account_id::text,true),
                venue_id,session_id
            FROM club.d2_binding()
            """,c);
        await using var plan=new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, SETTINGS, FORMAT JSON) "+
            PostgresVenueAuthority.VenueSql,c);
        await using(var r=await txScope.ExecuteReaderAsync(ct))
        {
            Require(await r.ReadAsync(ct),"missing D2 binding");
            plan.Parameters.AddWithValue("tenant",Guid.Parse(r.GetString(0)));
            plan.Parameters.AddWithValue("subject",Guid.Parse(r.GetString(1)));
            plan.Parameters.AddWithValue("venue",r.GetGuid(2));
            plan.Parameters.AddWithValue("session",r.GetGuid(3));
            Require(!await r.ReadAsync(ct),"ambiguous D2 binding");
        }
        using var doc=JsonDocument.Parse((string)(await plan.ExecuteScalarAsync(ct))!);
        var root=doc.RootElement[0].GetProperty("Plan");
        Require(root.GetProperty("Actual Rows").GetDecimal()==1,"joined query scope");
        Console.WriteLine($"D2 runtime plan: 1 row, {root.GetProperty("Shared Hit Blocks")} buffer hits, "+
            $"{root.GetProperty("Shared Read Blocks")} reads.");
        await using var check=new NpgsqlCommand("""
            SELECT (SELECT count(*)=1 FROM migo_session_store.verified_session)
              AND (SELECT count(*)=1 FROM migo_session_store.membership_admission)
              AND (SELECT count(*)=1 FROM migo_d2_scope.venue_admission)
              AND (SELECT count(*)=1 FROM migo_c1_read.venue_grant)
              AND (SELECT count(*)=1 FROM migo_c1_read.tenant_state)
            """,c);
        Require(await check.ExecuteScalarAsync(ct) is true,"foreign D2 fact");
    }

    private static async Task CheckFailures(NpgsqlDataSource pool,NpgsqlConnection observer,Assignment owner,CancellationToken ct)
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
            Require(await Value("SELECT count(*) FROM club.tariff_log") is 0L,"unconfirmed staff read");
            await using(var attach=new NpgsqlCommand("SELECT set_config('club.tariff_session',$1,true)",c))
            {
                attach.Parameters.AddWithValue(owner.Session.ToString("D"));
                await attach.ExecuteNonQueryAsync(ct);
            }
            Require(await Value("SELECT club.admit_staff(gen_random_uuid())") is false,"wrong view");
            await using(var attach=new NpgsqlCommand("SELECT club.admit_staff($1)",c))
            {
                attach.Parameters.AddWithValue(owner.View);
                Require(await attach.ExecuteScalarAsync(ct) is true,"confirmed assignment");
            }
            await Value("SET LOCAL join_collapse_limit=6");
            await CheckVenueQuery(c,ct);
            Require(await Value("SHOW join_collapse_limit") is "6","binding leaked planner settings");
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
            Require(await Value("SELECT club.staff_id()=0 AND club.actor() IS NULL AND NOT EXISTS (SELECT FROM club.tariff_log)") is true,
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
