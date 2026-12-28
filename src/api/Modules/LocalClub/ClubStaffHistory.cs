using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StaffHistoryRequest(string Actor, string Action, Guid? Run, int? Revision,
    bool? Personal, bool? AdminShifts, int? Person, string? Role, int? Before);

internal sealed partial class ClubStore
{
    private sealed record HistoryRights(int Revision, bool Personal, bool AdminShifts, int Person);

    internal async Task<IResult> StaffHistory(HttpContext http, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<StaffHistoryRequest>(ct);
            if (cmd?.Actor is not ("owner" or "admin" or "coach" or "finance")) throw new ClubFailure("denied");
            var save = cmd.Action=="save";
            if (save && cmd.Actor!="owner") throw new ClubFailure("denied");
            if (cmd.Action is not ("options" or "save" or "access" or "hours") ||
                cmd.Action is "options" or "save" && (cmd.Role!=null || cmd.Person!=null || cmd.Before!=null) ||
                cmd.Action=="options" && (cmd.Run!=null || cmd.Revision!=null) ||
                cmd.Action!="options" && cmd.Revision is not >=0 ||
                (save ? cmd.Personal==null || cmd.AdminShifts==null : cmd.Personal!=null || cmd.AdminShifts!=null))
                throw new ClubFailure("invalid");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var access = await BindWeb(tx,cmd.Actor,http,ct) ?? throw new ClubFailure("denied");
            if (cmd.Action!="options" && cmd.Run!=run) throw new ClubFailure("reset");
            var site = ClubSite.Home;
            // A revocation and every page read share the same club-wide gate.
            var gate = save ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
            await using (var guard = Query(c,$"SELECT {gate}(hashtextextended($1,0))",$"club:staff-history:{site.Tenant}"))
                await guard.ExecuteNonQueryAsync(ct);
            await RequireWebAccess(tx,access,ct,save);
            await using (var exists = Query(c,"SELECT to_regclass('club.history_policy') IS NOT NULL"))
                if (await exists.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("upgrade_required");
            HistoryRights rights;
            await using (var query = Query(c,"SELECT revision,personal,admin_shifts,club.staff_id() FROM club.history_options($1,$2)",
                site.Tenant,site.Venue))
            await using (var row = await query.ExecuteReaderAsync(ct))
            {
                if (!await row.ReadAsync(ct)) throw new ClubFailure("denied");
                rights = new(row.GetInt32(0),row.GetBoolean(1),row.GetBoolean(2),row.GetInt32(3));
            }
            if (cmd.Action is "hours" or "access")
            {
                var history = await HistoryPage(c,site,cmd,rights,ct);
                await CommitWeb(tx,access,ct);
                return Results.Json(new { run, rights.Revision, history });
            }
            if (save)
            {
                if (cmd.Revision!=rights.Revision) throw new ClubFailure("stale");
                if (cmd.Personal!=rights.Personal || cmd.AdminShifts!=rights.AdminShifts)
                {
                    rights = new(checked(rights.Revision+1),cmd.Personal!.Value,cmd.AdminShifts!.Value,rights.Person);
                    await using var change = Query(c,"""
                        INSERT INTO club.history_policy(tenant,tenant_id,revision,personal,admin_shifts,session_id,account_id)
                        VALUES($1,$2,$3,$4,$5,$6,$7)
                        """,site.Tenant,access.Scope.Scope.TenantId,rights.Revision,rights.Personal,rights.AdminShifts,
                        access.Session,access.Scope.SubjectId);
                    await change.ExecuteNonQueryAsync(ct);
                }
            }
            var coaches = new List<object>();
            if (cmd.Actor=="admin" && rights.AdminShifts)
            {
                await using var q = Query(c,"SELECT person,label FROM club.coaches() ORDER BY person");
                await using var r = await q.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) coaches.Add(new { person=r.GetInt32(0), name=r.GetString(1) });
            }
            await CommitWeb(tx,access,ct,save);
            return Results.Json(new { run, rights.Revision, rights.Personal, rights.AdminShifts, coaches });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch
            {
                "denied"=>403, "invalid"=>400, "stale" or "reset" or "upgrade_required"=>409, _=>503
            });
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }

    private static async Task<object> HistoryPage(NpgsqlConnection c,ClubSite site,
        StaffHistoryRequest cmd,HistoryRights rights,CancellationToken ct)
    {
        // With no target, resolve only the current assignment on the server.
        var self = cmd.Person==null && cmd.Role==null;
        var person = cmd.Person ?? rights.Person;
        var role = cmd.Role ?? cmd.Actor;
        if ((cmd.Person==null)!=(cmd.Role==null) || person<=0 || cmd.Before is <=1 ||
            role is not ("owner" or "admin" or "finance" or "coach") || cmd.Action=="hours" && role!="coach")
            throw new ClubFailure("invalid");
        if (cmd.Actor!="owner" && !(self && rights.Personal) &&
            !(cmd.Actor=="admin" && rights.AdminShifts && cmd.Action=="hours"))
            throw new ClubFailure("denied");
        if (cmd.Revision!=rights.Revision) throw new ClubFailure("stale");
        var entries = new List<object>();
        bool more = false;
        await using var query = Query(c,"""
            SELECT revision,recorded_at,changed_by,enabled,previous,hours
            FROM club.staff_history($1,$2,$3,$4,$5,$6) ORDER BY revision DESC
            """,site.Tenant,site.Venue,cmd.Action,role,person,cmd.Before ?? int.MaxValue);
        await using var row = await query.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
        {
            if (entries.Count==12) { more=true; break; }
            var revision = row.GetInt32(0);
            var at = ClubRules.Local(new(row.GetDateTime(1)));
            int? author = row.IsDBNull(2) ? null : row.GetInt32(2);
            if (cmd.Action=="access") entries.Add(new { revision, at, author, enabled=row.GetBoolean(3) });
            else entries.Add(new { revision, at, author, previous=row.GetFieldValue<int[]>(4), hours=row.GetFieldValue<int[]>(5) });
        }
        return new { entries, more };
    }
}
