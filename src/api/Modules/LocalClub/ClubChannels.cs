using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ChannelsRequest(string Actor, string Action, Guid? Run, int? Revision, int? CardVersion,
    Guid? Key, string? Telegram, string? Max, string? Preferred);

internal sealed partial class ClubStore
{
    private sealed record Plan(int Revision, int CardVersion, string Telegram, string Max, string Preferred);

    private static async Task<Plan> ReadPlan(NpgsqlConnection c, string actor, CancellationToken ct)
    {
        await using var q = Query(c, """
            SELECT p.revision,a.card_version,p.card_version,p.telegram,p.max_mode,p.preferred
            FROM club.channel_plan p JOIN club.access a USING(tenant,venue,actor)
            WHERE p.tenant=1 AND p.venue=1 AND p.actor=$1 ORDER BY p.revision DESC LIMIT 1
            """, actor);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
        // Restoring access never renews channel consent.
        bool valid = r.GetInt32(1) == r.GetInt32(2);
        return new(r.GetInt32(0), r.GetInt32(1), valid ? r.GetString(3) : "off",
            valid ? r.GetString(4) : "off", valid ? r.GetString(5) : "telegram");
    }

    private static async Task SavePlan(NpgsqlConnection c, ChannelsRequest cmd, Plan plan, CancellationToken ct)
    {
        bool Mode(string? mode) => cmd.Actor == "owner"
            ? mode is "off" or "delivered" or "failed" or "unknown" : mode is "off" or "allow";
        if (cmd.Key is not Guid key || key == Guid.Empty || cmd.Revision is not > 0 || cmd.CardVersion is not > 0 ||
            !Mode(cmd.Telegram) || !Mode(cmd.Max) || cmd.Preferred is not ("telegram" or "max") ||
            cmd.Actor == "owner" && cmd.Preferred != "telegram") throw new ClubFailure("invalid");
        await using var replay = Query(c, """
            SELECT revision-1=$2 AND card_version=$3 AND telegram=$4 AND max_mode=$5 AND preferred=$6
            FROM club.channel_plan WHERE tenant=1 AND venue=1 AND actor=club.actor() AND staff_id=club.staff_id() AND request_id=$1
            """, key, cmd.Revision.Value, cmd.CardVersion.Value, cmd.Telegram!, cmd.Max!, cmd.Preferred);
        if (await replay.ExecuteScalarAsync(ct) is bool same)
        {
            if (!same) throw new ClubFailure("invalid");
            return;
        }
        if (cmd.Revision != plan.Revision || cmd.CardVersion != plan.CardVersion) throw new ClubFailure("stale");
        if (cmd.Actor != "owner")
        {
            // A disabled route can still be revoked. Stale screens cannot grant a new opt-in.
            await using var allowed = Query(c, """
                SELECT (NOT $1 OR telegram<>'off') AND (NOT $2 OR max_mode<>'off')
                FROM club.channel_plan WHERE tenant=1 AND venue=1 AND actor='owner'
                ORDER BY revision DESC LIMIT 1
                """, cmd.Telegram == "allow" && plan.Telegram != "allow", cmd.Max == "allow" && plan.Max != "allow");
            if (await allowed.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
        }
        await using var insert = Query(c, """
            INSERT INTO club.channel_plan(tenant,venue,actor,revision,card_version,request_id,telegram,max_mode,preferred)
            VALUES(1,1,club.actor(),$1,$2,$3,$4,$5,$6)
            """, plan.Revision + 1, plan.CardVersion, key, cmd.Telegram!, cmd.Max!, cmd.Preferred);
        await insert.ExecuteNonQueryAsync(ct);
    }

    internal async Task<IResult> Channels(HttpContext http, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<ChannelsRequest>(ct);
            if (cmd?.Actor is not ("owner" or "admin" or "player" or "guest")) throw new ClubFailure("denied");
            if (cmd.Action is not ("read" or "save")) throw new ClubFailure("invalid");
            if (cmd.Action == "save" && cmd.Run != run) throw new ClubFailure("reset");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var (_,admission) = await BindProfile(tx, cmd.Actor, http, ct);
            await using (var gate = Query(c, "SELECT pg_advisory_xact_lock(hashtextextended('club:channels:1:1',0))"))
                await gate.ExecuteNonQueryAsync(ct);
            var plan = await ReadPlan(c, cmd.Actor, ct);
            if (cmd.Action == "save")
            {
                await SavePlan(c, cmd, plan, ct);
                plan = await ReadPlan(c, cmd.Actor, ct);
            }
            await using var q = Query(c, """
                SELECT telegram<>'off',max_mode<>'off' FROM club.channel_plan
                WHERE tenant=1 AND venue=1 AND actor='owner' ORDER BY revision DESC LIMIT 1
                """);
            bool telegram, max;
            await using (var r = await q.ExecuteReaderAsync(ct))
            {
                if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
                telegram = r.GetBoolean(0);
                max = r.GetBoolean(1);
            }
            await CommitWeb(tx,admission,ct);
            return Results.Json(new { run, plan, available = new { telegram, max } });
        }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure e)
        {
            int status = e.Code switch { "invalid" => 400, "denied" => 403, _ => 409 };
            return Results.Json(new { error = e.Code }, statusCode: status);
        }
        catch (NpgsqlException) { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
    }
}
