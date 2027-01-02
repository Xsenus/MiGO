using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed record TariffAccess(ClubSite Site,string Actor,Guid Run,Guid Session,Guid? View=null);

internal sealed partial class ClubStore
{
    // One lock per venue. A write waits for already accepted quotes to commit. New bookings
    // use a fresh READ COMMITTED statement after the lock, not the snapshot before the wait.
    private static async Task TariffGate(NpgsqlConnection c, ClubSite site, bool exclusive, CancellationToken ct)
    {
        string guard = exclusive ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
        await using var q = Query(c,$"SELECT {guard}(hashtextextended($1,0))",site.Lock("tariffs"));
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task<TariffSheet> Prices(NpgsqlConnection c, ClubSite site, CancellationToken ct)
    {
        await using var q = Query(c,"SELECT rev,items FROM club.tariff_sheet($1,$2)",site.Tenant,site.Venue);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
        return new(r.GetInt32(0),JsonSerializer.Deserialize<ClubRate[]>(r.GetString(1))!);
    }

    private static async Task<TariffPlan> PlanAtVenue(NpgsqlConnection c, ClubSite site, CancellationToken ct)
    {
        await using var q = Query(c,"""
            SELECT revision,rules,admin_edit,same_day FROM club.tariff_log
            WHERE tenant=$1 AND venue=$2 ORDER BY revision DESC LIMIT 1
            """,site.Tenant,site.Venue);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
        return new(new(r.GetInt32(0),JsonSerializer.Deserialize<ClubRate[]>(r.GetString(1))!),
            new(r.GetBoolean(2),r.GetBoolean(3)));
    }

    private static async Task<(int Revision,string Action,byte[] Fingerprint)?> RateReceipt(
        NpgsqlConnection c, ClubSite site, Guid key, CancellationToken ct)
    {
        await using var q = Query(c,"""
            SELECT revision,action,fingerprint FROM club.tariff_log
            WHERE tenant=$1 AND venue=$2 AND actor=club.actor() AND staff_id=club.staff_id() AND request_id=$3
            """,site.Tenant,site.Venue,key);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return (r.GetInt32(0),r.GetString(1),r.GetFieldValue<byte[]>(2));
    }

    private static async Task<int> WriteRate(NpgsqlConnection c, ClubSite site, TariffRequest cmd, TariffPlan current,
        DateOnly today, CancellationToken ct)
    {
        if (!current.CanEdit(cmd.Actor) || cmd.Action=="policy" && cmd.Actor!="owner") throw new ClubFailure("denied");
        if (cmd.Key is not Guid key || key==Guid.Empty || cmd.Revision is not > 0) throw new ClubFailure("invalid");
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd));
        if (await RateReceipt(c,site,key,ct) is { } receipt)
        {
            if (!receipt.Fingerprint.SequenceEqual(fingerprint)) throw new ClubFailure("invalid");
            return receipt.Revision;
        }

        var next = current.Change(cmd,today);
        var target = cmd.Action=="add" ? next.Sheet.Rules[^(cmd.Bands?.Length ?? 1)].Id : cmd.Id;
        await using var insert = Query(c,"""
            INSERT INTO club.tariff_log(tenant,venue,revision,actor,request_id,fingerprint,action,rule_id,
                admin_edit,same_day,rules)
            VALUES($1,$2,$3,club.actor(),$4,$5,$6,nullif($7,'00000000-0000-0000-0000-000000000000'::uuid),$8,$9,$10::jsonb)
            """,site.Tenant,site.Venue,next.Sheet.Revision,key,fingerprint,cmd.Action,target ?? Guid.Empty,
            next.Policy.AdminEdit,next.Policy.SameDay,JsonSerializer.Serialize(next.Sheet.Rules));
        if (await insert.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("denied");
        return next.Sheet.Revision;
    }

    // An add always appends to its own immutable snapshot. The recorded id marks
    // the first new rule, including for single additions written before groups.
    private static ClubRate[]? AddedRates(NpgsqlDataReader r)
    {
        if (r.IsDBNull(10)) return null;
        var rules = JsonSerializer.Deserialize<ClubRate[]>(r.GetString(10))!;
        int first = Array.FindIndex(rules,rule=>rule.Id==r.GetGuid(3));
        return first>=0 && first<rules.Length-1 ? rules[first..] : null;
    }

    private static async Task RequireStaff(NpgsqlConnection c, bool write, CancellationToken ct)
    {
        await using var q = Query(c,"SELECT club.staff_session_ok($1)",write);
        if (await q.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("denied");
    }

    internal async Task<IResult> Tariffs(HttpContext http, Func<string,TariffAccess?> resolve, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<TariffRequest>(ct);
            if (cmd?.Actor is not ("owner" or "admin")) throw new ClubFailure("denied");
            var access = resolve(cmd.Actor);
            if (access is null || access.Actor!=cmd.Actor || access.Run==Guid.Empty || access.Session==Guid.Empty ||
                access.Site.Tenant<=0 || access.Site.Venue<=0) throw new ClubFailure("denied");
            var site = access.Site;
            var run = access.Run;
            bool preview = cmd.Action=="preview";
            bool paging = cmd.Action=="history";
            bool editor = cmd.Action!="read" && !paging;
            bool checking = cmd.Action=="lookup";
            if (checking!=(cmd.Lookup is not null)) throw new ClubFailure("invalid");
            bool write = editor && !preview && !checking;
            if (!preview && cmd.Compare.HasValue) throw new ClubFailure("invalid");
            if (!preview && (cmd.StopFrom.HasValue ? cmd.Action!="stop" || cmd.Original is null :
                    cmd.Action!="reprice" && cmd.Original is not null)) throw new ClubFailure("invalid");
            if (!paging && cmd.HistoryThrough.HasValue) throw new ClubFailure("invalid");
            if (!editor && cmd.Bands is not null) throw new ClubFailure("invalid");
            if ((editor || paging || cmd.Run.HasValue) && cmd.Run!=run) throw new ClubFailure("reset");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await Bind(c,site,access.Actor,ct);
            await Policy(c,site,false,ct);
            await TariffGate(c,site,write,ct);
            // A session can expire or be revoked while the request waits for the tariff gate.
            VenueAccess? admission = null;
            if (access.View is Guid view) admission = await Admit(tx,access.Session,view,ct);
            else
            {
                await using var bind = Query(c,"SELECT set_config('club.tariff_session',$1,true)",access.Session.ToString("D"));
                await bind.ExecuteNonQueryAsync(ct);
            }
            await RequireStaff(c,editor,ct);
            var plan = await PlanAtVenue(c,site,ct);
            Guid? tariffPartition = admission is { Staff:true } ? CalendarPartition.For(admission.Scope) : null;
            if (checking)
            {
                if (tariffPartition is null || !plan.CanEdit(cmd.Actor)) throw new ClubFailure("denied");
                var key = cmd.ReceiptKey();
                var receipt = await RateReceipt(c,site,key,ct);
                if (receipt is { } entry && (entry.Action!=cmd.Lookup || entry.Revision!=cmd.Revision+1 ||
                    entry.Revision>plan.Sheet.Revision)) throw new ClubFailure("invalid");
                await CommitWeb(tx,admission,ct,true);
                return Results.Json(new { run, actor=cmd.Actor, tariffPartition, key, cmd.Lookup,
                    saved=receipt?.Revision, plan.Sheet.Revision });
            }
            var day = ClubRules.Midnight(await Now(c,ct));
            var today = DateOnly.FromDateTime(day.Date);
            if (preview)
            {
                if (cmd.StopFrom.HasValue)
                {
                    var check = plan.PreviewStop(cmd,today);
                    if (admission is null) await RequireStaff(c,true,ct);
                    await CommitWeb(tx,admission,ct,true);
                    return Results.Json(new { run, actor=cmd.Actor, plan.Sheet.Revision, today,
                        cmd.Id, cmd.Original, cmd.StopFrom, check.Effective, check.Retained, check.Prices });
                }
                if (cmd.Original is not null)
                {
                    var check = plan.PreviewReplacement(cmd,today);
                    if (admission is null) await RequireStaff(c,true,ct);
                    await CommitWeb(tx,admission,ct,true);
                    return Results.Json(new { run, actor=cmd.Actor, plan.Sheet.Revision, today,
                        cmd.Id, cmd.Original, cmd.Band, check.Retained, check.Conflict });
                }
                var conflict = plan.Preview(cmd,today,out var prices);
                if (admission is null) await RequireStaff(c,true,ct);
                await CommitWeb(tx,admission,ct,true);
                if (prices is not null)
                    return Results.Json(new { run, actor=cmd.Actor, plan.Sheet.Revision, today, conflict, prices });
                return Results.Json(new { run, actor=cmd.Actor, plan.Sheet.Revision, today, conflict });
            }
            int? saved = null;
            if (write)
            {
                saved = await WriteRate(c,site,cmd,plan,today,ct);
                plan = await PlanAtVenue(c,site,ct);
            }
            var through = paging ? cmd.HistoryEnd(plan.Sheet.Revision) : plan.Sheet.Revision;
            const int pageSize = 12;
            var after = Math.Max(1,through-pageSize);
            var history = new List<object>(through-after);
            await using (var q = Query(c,"""
                SELECT h.revision,h.actor,h.action,h.rule_id,h.recorded_at,h.admin_edit,h.same_day,
                    (SELECT item->'Band' FROM jsonb_array_elements(
                        CASE WHEN h.action='stop' THEN prev.rules ELSE h.rules END) item
                     WHERE item->>'Id'=h.rule_id::text),
                    (SELECT item->'Band' FROM jsonb_array_elements(prev.rules) item
                     WHERE h.action='reprice' AND item->>'Id'=h.rule_id::text), h.author,
                    CASE WHEN h.action='add' THEN h.rules END,
                    CASE WHEN h.action='stop' THEN
                        (SELECT item->'Band'->>'Through' FROM jsonb_array_elements(h.rules) item
                         WHERE item->>'Id'=h.rule_id::text) END
                FROM club.tariff_log h
                LEFT JOIN club.tariff_log prev ON h.action IN ('stop','reprice') AND
                    (prev.tenant,prev.venue,prev.revision)=(h.tenant,h.venue,h.revision-1)
                WHERE h.tenant=$1 AND h.venue=$2 AND h.revision>$3 AND h.revision<=$4
                ORDER BY h.revision DESC
                """,site.Tenant,site.Venue,after,through))
            await using (var r = await q.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct))
                    history.Add(new { author=r.GetString(9), revision=r.GetInt32(0), actor=r.GetString(1), action=r.GetString(2),
                        id=r.IsDBNull(3) ? (Guid?)null : r.GetGuid(3), at=ClubRules.Local(new(r.GetDateTime(4))),
                        adminEdit=r.GetBoolean(5),sameDay=r.GetBoolean(6),
                        band=r.IsDBNull(7) ? null : JsonSerializer.Deserialize<RateBand>(r.GetString(7)),
                        previous=r.IsDBNull(8) ? null : JsonSerializer.Deserialize<RateBand>(r.GetString(8)),
                        added=AddedRates(r), retainedThrough=r.IsDBNull(11) ? null : r.GetString(11) });
            if (paging)
            {
                if (history.Count!=through-after) throw new ClubFailure("stale");
                if (admission is null) await RequireStaff(c,false,ct);
                await CommitWeb(tx,admission,ct,false);
                return Results.Json(new { run, actor=cmd.Actor, plan.Sheet.Revision, historyThrough=through, history });
            }
            // Recheck the deadline after all reads and possible writes, including receipt replay.
            bool mayEdit=plan.CanEdit(cmd.Actor);
            if (!write && mayEdit)
            {
                await using var edit = Query(c,"SELECT club.staff_session_ok(true)");
                mayEdit = await edit.ExecuteScalarAsync(ct) is true;
            }
            if (admission is null) await RequireStaff(c,write,ct);
            await CommitWeb(tx,admission,ct,write);
            return Results.Json(new { run, actor=cmd.Actor, tariffPartition, saved, plan.Sheet.Revision, plan.Policy, today,
                last=today.AddDays(365), canEdit=mayEdit, history,
                defaults=new { day=ClubRules.Price(day.AddHours(9)),evening=ClubRules.Price(day.AddHours(17)),
                    coach=ClubRules.Coaching }, rules=plan.Sheet.Rules.Where(r=>r.Band.AppliesBetween(today,r.Band.Through)) });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            int status = e.Code switch { "invalid"=>400, "denied"=>403, _=>409 };
            return Results.Json(new { error=e.Code },statusCode:status);
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }
}
