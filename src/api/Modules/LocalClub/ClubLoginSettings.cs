using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record SettingsRequest(string Action, int? Revision, string[]? Rules);
    private sealed record LoginSettings(int Revision, string[] Rules, bool Temporary,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Independent=false);

    // One local installation per process. Changes replace the entire set of
    // pending attempts. Never resurrect an older set on a late database read.
    private readonly object loginGate = new();
    private int loginRevision = -1;
    private ClubChannelSignIn? activeLogin;
    private readonly string[] launchRules = LaunchRules();

    private static string[] LaunchRules()
    {
        if (Environment.GetEnvironmentVariable("CLUB_CHANNEL_SIGNIN") is not { } json) return [];
        _ = new ClubChannelSignIn(json);
        return JsonSerializer.Deserialize<string[]>(json)!;
    }

    private async Task<LoginSettings> ReadLoginSettings(NpgsqlConnection c, CancellationToken ct)
    {
        // Original v5 installations remain usable without changing them on open.
        await using var exists = Query(c,"SELECT to_regclass('club.channel_login') IS NOT NULL");
        if (await exists.ExecuteScalarAsync(ct) is not true)
            return new(0,launchRules,launchRules.Length!=0);
        await using var q = Query(c,"""
            SELECT revision,rules FROM club.channel_login WHERE tenant=1 ORDER BY revision DESC LIMIT 1
            """);
        await using var row = await q.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) throw new ClubFailure("unavailable");
        var revision = row.GetInt32(0);
        if (revision==1 && launchRules.Length!=0) return new(1,launchRules,true);
        return new(revision,row.GetFieldValue<string[]>(1),false);
    }

    private static async Task LockLoginSettings(NpgsqlConnection c, bool edit, CancellationToken ct)
    {
        var query = edit ? "SELECT pg_advisory_xact_lock(hashtextextended('club:channel-login:1',0))"
                         : "SELECT pg_advisory_xact_lock_shared(hashtextextended('club:channel-login:1',0))";
        await using var gate = Query(c,query);
        await gate.ExecuteNonQueryAsync(ct);
    }

    // Serialize the final issuance with an owner change, including a change
    // away and back to the same mode while the request was pending.
    private static async Task RequireLoginRevision(NpgsqlConnection c, int revision, CancellationToken ct)
    {
        if (revision==0) return;
        await LockLoginSettings(c,false,ct);
        await using var latest = Query(c,"""
            SELECT revision FROM club.channel_login WHERE tenant=1 ORDER BY revision DESC LIMIT 1
            """);
        if (await latest.ExecuteScalarAsync(ct) is not int current || current!=revision)
            throw new ClubFailure("stale");
    }

    internal async Task<IResult> WithLogin(Func<ClubChannelSignIn,Task<IResult>> action, CancellationToken ct)
    {
        try
        {
            LoginSettings settings;
            await using (var c = await data.OpenConnectionAsync(ct))
                settings = await ReadLoginSettings(c,ct);
            ClubChannelSignIn? channel;
            lock (loginGate)
            {
                if (settings.Revision<loginRevision) throw new ClubFailure("stale");
                if (settings.Revision>loginRevision)
                {
                    activeLogin = settings.Rules.Length==0 ? null :
                        new ClubChannelSignIn(JsonSerializer.Serialize(settings.Rules)) { Revision=settings.Revision };
                    loginRevision = settings.Revision;
                }
                channel = activeLogin;
            }
            return channel is null ? Results.NotFound() : await action(channel);
        }
        catch (ClubFailure e) { return Results.Json(new { error=e.Code },statusCode:e.Code=="stale" ? 409 : 503); }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }

    internal async Task<IResult> StaffLoginSettings(HttpContext http, CancellationToken ct)
    {
        try
        {
            var independent=http.RequestServices.GetRequiredService<ClubStaff>().Approvals is { HasClients:true };
            var cmd = await http.Request.ReadFromJsonAsync<SettingsRequest>(ct);
            await using var c = await data.OpenConnectionAsync(ct);
            if (cmd is { Action:"options", Revision:null, Rules:null })
                return Results.Json((await ReadLoginSettings(c,ct)) with { Independent=independent });
            if (cmd is not { Action:"save", Revision:>0, Rules:{ Length:<=8 } rules })
                throw new ClubFailure("invalid");
            if (rules.Length!=0) _ = new ClubChannelSignIn(JsonSerializer.Serialize(rules));
            Array.Sort(rules,StringComparer.Ordinal);

            await using var tx = await c.BeginTransactionAsync(ct);
            var access = await BindWeb(tx,"owner",http,ct) ?? throw new ClubFailure("denied");
            await LockLoginSettings(c,true,ct);
            var current = await ReadLoginSettings(c,ct);
            if (current.Revision==0) throw new ClubFailure("denied");
            if (cmd.Revision!=current.Revision) throw new ClubFailure("stale");
            var result = current;
            if (current.Temporary || !rules.SequenceEqual(current.Rules))
            {
                result = new(checked(current.Revision+1),rules,false);
                await using var insert = Query(c,"""
                    INSERT INTO club.channel_login(tenant,tenant_id,revision,rules,session_id,account_id)
                    VALUES(1,$1,$2,$3,$4,$5)
                    """,access.Scope.Scope.TenantId,result.Revision,(object)rules,access.Session,access.Scope.SubjectId);
                if (await insert.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("stale");
            }
            await CommitWeb(tx,access,ct,edit:true);
            return Results.Json(result with { Independent=independent });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch
            {
                "stale"=>409, "denied"=>403, "invalid"=>400, _=>503
            });
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }
}
