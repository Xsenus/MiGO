using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RecoveryCommand(string Actor,string Action,string? Provider,Guid? Version,
        int? Revision,bool? Allowed,string? Code,Guid? Request,bool? Confirmed)
    {
        public override string ToString() => nameof(RecoveryCommand);
        internal bool Valid()
        {
            if (Actor is not ("owner" or "admin" or "coach" or "finance")) return false;
            if (Action is "policy" or "save")
                return Provider is null && Version is null && Request is null && Confirmed is null &&
                    (Action=="save" ? Actor=="owner" && Revision>0 && Allowed.HasValue && Code is not null :
                     Revision is null && Allowed is null && Code is null);
            if (Revision.HasValue || Allowed.HasValue || Code is not null || Provider is not ("Max" or "Telegram") ||
                Version is null || Version==Guid.Empty) return false;
            if (Action=="preview") return Request is null && Confirmed is null;
            return Request.HasValue && Request!=Guid.Empty &&
                (Action is "simulate" or "confirm" && Confirmed==true ||
                 Action is "cancel" or "check" && Confirmed is null);
        }
    }

    private sealed record RecoveryAttempt(VenueAccess Source, StandExternalIdentity Identity, Guid Link,
        int Policy, ReissueMember[] Members, Guid Primary, DateTimeOffset Created, DateTimeOffset Expires,
        StandVerifiedRecovery? Proof=null);
    private readonly Dictionary<Guid,RecoveryAttempt> recoveries = new();

    private Guid Remember(RecoveryAttempt entry)
    {
        lock (recoveries)
        {
            foreach (var item in recoveries.Where(p=>p.Value.Expires<=entry.Created ||
                         p.Value.Source.Session==entry.Source.Session).ToArray())
                recoveries.Remove(item.Key);
            if (recoveries.Count>=64) throw new ClubFailure("limit");
            var request = Guid.NewGuid();
            recoveries.Add(request,entry);
            return request;
        }
    }

    private RecoveryAttempt TakeRecovery(Guid request, VenueAccess access, string action)
    {
        lock (recoveries)
        {
            if (!recoveries.TryGetValue(request,out var entry) || entry.Source!=access)
                throw new ClubFailure("stale");
            if (action!="check" && (action!="confirm" || entry.Proof is not null)) recoveries.Remove(request);
            return entry;
        }
    }

    private static async Task<ChannelRule> RecoveryPolicy(NpgsqlConnection c, VenueAccess access,
        RecoveryCommand? cmd,CancellationToken ct)
    {
        bool change = cmd?.Action=="save";
        var tenant = access.Scope.Scope.TenantId;
        string gate = change ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
        await using (var hold = Query(c,$"SELECT {gate}(hashtextextended($1,0))","club:recovery:"+tenant.ToString("D")))
            await hold.ExecuteNonQueryAsync(ct);
        ChannelRule rule;
        await using (var q = Query(c,"""
            SELECT revision,allowed FROM club.recovery_policy WHERE tenant_id=$1 ORDER BY revision DESC LIMIT 1
            """,tenant))
        await using (var r = await q.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
            rule = new(r.GetInt32(0),r.GetBoolean(1));
        }
        if (!change || cmd is null) return rule;
        if (cmd.Revision!=rule.Revision) throw new ClubFailure("stale");
        if (cmd.Allowed==rule.Allowed) return rule;
        var next = new ChannelRule(checked(rule.Revision+1),cmd.Allowed!.Value);
        await using var write = Query(c,"""
            INSERT INTO club.recovery_policy(tenant_id,revision,allowed,session_id,account_id)
            VALUES($1,$2,$3,$4,$5)
            """,tenant,next.Revision,next.Allowed,access.Session,access.Scope.SubjectId);
        if (await write.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("stale");
        return next;
    }

    private static async Task<(ReissueMember[] Rows,Guid Primary)> RecoveryRoles(NpgsqlConnection c,ClubStaff staff,
        VenueAccess access,string actor,CancellationToken ct)
    {
        await using var q = Query(c,"SELECT * FROM club.recovery_roles()");
        await using var r = await q.ExecuteReaderAsync(ct);
        var rows = new List<ReissueMember>();
        Guid primary = Guid.Empty;
        while (await r.ReadAsync(ct))
        {
            var entry = new ReissueMember(new(r.GetString(0),r.GetInt32(1),r.GetGuid(2)),r.GetString(3),
                r.GetBoolean(4),r.GetInt32(5),r.GetGuid(6));
            rows.Add(entry);
            if (r.GetBoolean(7))
            {
                if (primary!=Guid.Empty && primary!=entry.Stamp) throw new ClubFailure("stale");
                primary=entry.Stamp;
            }
        }
        if (primary==Guid.Empty || rows.Count is <1 or >4 || rows.Any(m=>m.Subject.Actor=="owner") ||
            !rows.Any(m=>m.Subject.Actor==actor && m.Subject.Account==access.Scope.SubjectId && m.Enabled))
            throw new ClubFailure("denied");
        var group = staff.Links.Find(access.Scope.SubjectId);
        if (group is not null)
        {
            group.Match(access.Scope,actor);
            if (!rows.Select(m=>m.Subject).SequenceEqual(group.Subjects.OrderBy(m=>m.Actor,StringComparer.Ordinal)) ||
                !rows.Any(m=>m.Subject==group.Credentials[0][0] && m.Stamp==primary)) throw new ClubFailure("stale");
        }
        else if (rows.Any(m=>m.Stamp!=primary)) throw new ClubFailure("stale");
        return (rows.ToArray(),primary);
    }

    private static async Task<IResult> FinishRecovery(NpgsqlTransaction tx,VenueAccess access,string provider,
        Guid link,int policy,Guid primary,DateTimeOffset deadline,CancellationToken ct)
    {
        var c=tx.Connection!;
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(code));
        // This write ends its own session. Check D2 at the last live point.
        await RequireWebAccess(tx,access,ct,false);
        await using var issue = Query(c,"SELECT club.recover_code($1,$2,$3,$4,$5,$6)",
            provider,link,policy,primary,deadline,digest);
        if (await issue.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
        // Even a private, transaction-local authorization must be closed in D2
        // before any replacement is committed. A missing row fails closed.
        await using var closed = Query(c,"""
            SELECT revoked_at IS NOT NULL AND clock_timestamp()<$4
            FROM migo_session_store.verified_session
            WHERE tenant_id=$1 AND account_id=$2 AND session_id=$3
            """,access.Scope.Scope.TenantId,access.Scope.SubjectId,access.Session,deadline);
        if (await closed.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
        await tx.CommitAsync(ct);
        return Results.Json(new { code });
    }

    // Account, installation and expected profile always come from D2.
    // The local simulator and an independent approval are mutually exclusive.
    internal async Task<IResult> StaffRecovery(HttpContext http,ClubStaff staff,NpgsqlDataSource issuer,CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<RecoveryCommand>(ct);
            if (cmd is null || !cmd.Valid()) throw new ClubFailure("invalid");
            if (cmd.Action=="simulate" && staff.Approvals is not null ||
                cmd.Action is "check" or "confirm" && staff.Approvals is null) throw new ClubFailure("denied");
            await using var c = await issuer.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            if (cmd.Action is "simulate" or "confirm") await LockIssuance(c,true,ct);
            var access = await BindWeb(tx,cmd.Actor,http,ct) ?? throw new ClubFailure("denied");
            await using var exists = Query(c,"SELECT to_regclass('club.recovery_policy') IS NOT NULL");
            if (await exists.ExecuteScalarAsync(ct) is not true) return Results.NotFound();
            if (cmd.Action=="save") await VerifyPersonalCode(c,staff,access,"owner",cmd.Code,ct);
            var rule = await RecoveryPolicy(c,access,cmd,ct);
            if (cmd.Action is "policy" or "save")
            {
                await CommitWeb(tx,access,ct,cmd.Action=="save");
                return Results.Json(rule);
            }
            if (cmd.Actor=="owner") throw new ClubFailure("denied");
            var entry = cmd.Request is Guid request ? TakeRecovery(request,access,cmd.Action) : null;
            if (cmd.Action=="cancel")
            {
                await CommitWeb(tx,access,ct);
                return Results.Json(new { cancelled=true });
            }
            if (!rule.Allowed) throw new ClubFailure("denied");
            await LockProfile(c,access.Scope.SubjectId,ct);
            var profile = (await MessengerProfiles(c,ct)).Single(p=>p.Identity.Provider.ToString()==cmd.Provider);
            if (!profile.Confirmed || profile.Version!=cmd.Version) throw new ClubFailure("stale");
            if (staff.Approvals is { } approvals && !approvals.Registered(access.Scope.Scope.TenantId,profile.Identity))
                throw new ClubFailure("denied");
            var (rows,primary) = await RecoveryRoles(c,staff,access,cmd.Actor,ct);
            var now = await Now(c,ct);
            if (entry is null)
            {
                await CommitWeb(tx,access,ct);
                var expires = now.AddMinutes(1);
                var id = Remember(new(access,profile.Identity,cmd.Version!.Value,rule.Revision,rows,primary,now,expires));
                var members = rows.Select(m=>new {role=m.Subject.Actor,name=m.Name,enabled=m.Enabled});
                if (staff.Approvals is not null)
                    return Results.Json(new { request=id, members, expires, independent=true });
                return Results.Json(new { request=id, members, expires });
            }
            if (entry.Policy!=rule.Revision || entry.Identity!=profile.Identity || entry.Link!=cmd.Version ||
                entry.Primary!=primary || !entry.Members.SequenceEqual(rows) || now<entry.Created || now>=entry.Expires)
                throw new ClubFailure("stale");
            var signed = entry.Proof;
            if (cmd.Action=="check")
            {
                await CommitWeb(tx,access,ct);
                return Results.Json(new { approved=signed is not null && signed.OccurredAt<=now && now<signed.ExpiresAt });
            }
            if (cmd.Action=="simulate")
            {
                var subject = entry.Identity;
                var tenant = access.Scope.Scope.TenantId;
                var token = RandomNumberGenerator.GetBytes(32);
                var verifier = new StandChannelVerifier([new(subject.Provider,subject.InstallationId,tenant,
                    TimeSpan.FromMinutes(1),token,new Dictionary<long,Guid> { [profile.User]=subject.SubjectId })]);
                var launch = SimulateLaunch(token,profile.User,now,$"recover_{cmd.Request:N}");
                signed = verifier.VerifyRecovery(tenant,cmd.Request!.Value,subject,launch);
                if (signed is null || signed.OccurredAt>now || signed.OccurredAt.AddSeconds(1)<=now)
                    throw new ClubFailure("denied");
            }
            else if (signed is null)
            {
                await CommitWeb(tx,access,ct);
                return Results.Json(new { pending=true });
            }
            if (signed.Tenant!=access.Scope.Scope.TenantId || signed.Identity!=entry.Identity ||
                signed.Challenge!=cmd.Request || signed.OccurredAt>now || now>=signed.ExpiresAt)
                throw new ClubFailure("stale");
            var deadline = signed.ExpiresAt<entry.Expires ? signed.ExpiresAt : entry.Expires;
            return await FinishRecovery(tx,access,cmd.Provider!,entry.Link,rule.Revision,primary,deadline,ct);
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch
            {
                "limit"=>429, "denied"=>403, "stale"=>409, _=>400
            });
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }
}
