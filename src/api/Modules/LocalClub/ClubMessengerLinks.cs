using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MessengerRequest(string Actor, string Action, string? Provider, Guid? Request, Guid? Intent,
    int? Revision, bool? Allowed, Guid? Version, string? Code)
{
    internal bool Valid(bool supportsRemoval)
    {
        if (Actor is not ("coach" or "admin" or "finance" or "owner")) return false;
        if (Action=="policy")
            return supportsRemoval && Provider is null && Request is null && Intent is null && Code is null
                && Version is null && Revision is >0 && Allowed.HasValue;
        if (Action!="status" && Provider is not ("Telegram" or "Max")) return false;
        if (Action=="remove")
            return supportsRemoval && Request is null && Intent is null && Code is not null && Version.HasValue
                && Version!=Guid.Empty && Revision is >0 && Allowed is null;
        if (Version.HasValue || Revision.HasValue || Allowed.HasValue || Code is not null) return false;
        return Action switch
        {
            "status" => Provider is null && Intent is null && Request is null,
            "start" => Request.HasValue && Request!=Guid.Empty && Intent is null,
            "withdraw" or "simulate" => Intent.HasValue && Intent!=Guid.Empty && Request is null,
            _ => false
        };
    }
}

internal sealed partial class ClubStore
{
    private sealed record ChannelStatus(string Provider,bool Confirmed,Guid? Intent,DateTimeOffset? Expires,
        Guid? Version,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Independent);

    private sealed record MessengerProfile(StandExternalIdentity Identity, long User, bool Confirmed,
        Guid? Pending, Guid? Request, DateTimeOffset? Start, DateTimeOffset? Expiry, Guid? Version);

    private static async Task<MessengerProfile[]> MessengerProfiles(NpgsqlConnection c, CancellationToken ct)
    {
        var result = new List<MessengerProfile>();
        await using var q = Query(c,"SELECT * FROM club.link_status()");
        await using var r = await q.ExecuteReaderAsync(ct);
        // Early local-club/4 saves exposed the same status without request_id.
        // Never guess that an existing request belongs to a retried start.
        int start = r.GetOrdinal("starts_at"), expiry = r.GetOrdinal("expires_at");
        if (r.FieldCount is <8 or >10 || expiry!=start+1 || start!=(r.FieldCount==8 ? 6 : 7))
            throw new ClubFailure("unavailable");
        while (await r.ReadAsync(ct))
        {
            var provider = Enum.Parse<StandIdentityProvider>(r.GetString(0));
            result.Add(new(new(provider,r.GetGuid(1),r.GetGuid(2)),r.GetInt64(3),r.GetBoolean(4),
                r.IsDBNull(5) ? null : r.GetGuid(5), start==6 || r.IsDBNull(6) ? null : r.GetGuid(6),
                r.IsDBNull(start) ? null : new DateTimeOffset(r.GetDateTime(start)),
                r.IsDBNull(expiry) ? null : new DateTimeOffset(r.GetDateTime(expiry)),
                r.FieldCount<10 || r.IsDBNull(9) ? null : r.GetGuid(9)));
        }
        if (result.Count!=2 || result[0].Identity.Provider!=StandIdentityProvider.Max ||
            result[1].Identity.Provider!=StandIdentityProvider.Telegram) throw new ClubFailure("denied");
        return result.ToArray();
    }

    private static async Task LockProfile(NpgsqlConnection c, Guid account, CancellationToken ct)
    {
        await using var gate = Query(c,"SELECT pg_advisory_xact_lock(hashtextextended('club:profile:'||$1,0))",
            account.ToString("D"));
        await gate.ExecuteNonQueryAsync(ct);
    }

    private static string SimulateLaunch(byte[] token, long subject, DateTimeOffset now, string start)
    {
        var issued = now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var user = JsonSerializer.Serialize(new { id=subject });
        var fields = $"auth_date={issued}\nstart_param={start}\nuser={user}";
        var key = HMACSHA256.HashData("WebAppData"u8,token);
        var hash = Convert.ToHexString(HMACSHA256.HashData(key,Encoding.UTF8.GetBytes(fields)));
        return $"auth_date={issued}&start_param={start}&user={Uri.EscapeDataString(user)}&hash={hash}";
    }

    // A configured client supplies its own proof on a separate route.
    // The portal never receives launch data or a channel key.
    private async Task<bool> ApplyLink(IServiceProvider services, NpgsqlConnection c,
        VenueAccess access, MessengerProfile profile, MessengerRequest command, CancellationToken ct)
    {
        var session = new StandSessionSelection(access.Session,new(access.Scope.Scope.TenantId,access.Scope.SubjectId));
        var venue = access.Scope.Scope.VenueId!.Value;
        var id = profile.Identity;
        var approvals = services.GetRequiredService<ClubStaff>().Approvals;
        StandChannelVerifier verifier;
        byte[]? token = null;
        if (approvals is { HasClients:true })
        {
            if (command.Action=="simulate") throw new ClubFailure("denied");
            verifier = approvals.LinkVerifier(session.Scope,command.Actor,id) ?? throw new ClubFailure("denied");
        }
        else
        {
            token = RandomNumberGenerator.GetBytes(32);
            var route = new StandChannelInstallation(id.Provider,id.InstallationId,session.Scope.TenantId,
                TimeSpan.FromMinutes(1),token,new Dictionary<long,Guid> { [profile.User]=id.SubjectId });
            verifier = new StandChannelVerifier([route]);
        }
        var consent = new PostgresChannelConsent(services.GetRequiredKeyedService<NpgsqlDataSource>("channel_consent"),
            verifier,TimeSpan.FromMinutes(5));
        if (profile.Confirmed) return false;
        if (command.Action=="start")
        {
            if (profile.Pending.HasValue && profile.Request!=command.Request) return false;
            if (token is null) return await StartClientLink(c,consent,session,venue,profile,command,ct);
            return await consent.BeginAsync(session,venue,command.Request!.Value,id,ct) is not null;
        }
        if (profile.Pending is not Guid intent || command.Intent!=intent) return false;
        if (command.Action=="withdraw")
        {
            if (!await consent.WithdrawAsync(session,venue,intent,ct)) return false;
            if (token is null) ForgetLink(intent);
            return true;
        }
        if (command.Action!="simulate" || token is null || profile.Start is not { } start) return false;

        // Launch timestamps have second precision. Wait only for the first
        // representable instant after consent. Never round the proof into the future.
        var now = await Now(c,ct);
        var earliest = DateTimeOffset.FromUnixTimeSeconds(start.ToUnixTimeSeconds()+1);
        if (earliest>now)
        {
            if (earliest-now>TimeSpan.FromSeconds(1) || earliest>=profile.Expiry) return false;
            await Task.Delay(earliest-now+TimeSpan.FromMilliseconds(5),ct);
            now = await Now(c,ct);
        }
        var launch = SimulateLaunch(token,profile.User,now,intent.ToString("N"));
        var links = new PostgresChannelLinks(services.GetRequiredKeyedService<NpgsqlDataSource>("channel_writer"),verifier);
        return await links.ConfirmAsync(session,venue,intent,id.Provider,id.InstallationId,launch,ct);
    }

    internal async Task<IResult> MessengerLinks(HttpContext http, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<MessengerRequest>(ct);
            var staff = http.RequestServices.GetRequiredService<ClubStaff>();
            if (cmd is null || !cmd.Valid(staff.SupportsRemoval)) throw new ClubFailure("invalid");
            var pool = cmd.Action=="remove" ? http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login") : data;
            await using var c = await pool.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var access = await BindWeb(tx,cmd.Actor,http,ct) ?? throw new ClubFailure("denied");
            // Include status reads after closing and reopening a dialog while a
            // writer is in flight. Keep D2 row locks until we have the final state.
            await LockProfile(c,access.Scope.SubjectId,ct);
            var rule = staff.SupportsRemoval ? await ChannelPolicy(c,access,cmd,ct) : null;
            if (cmd.Action=="remove") await Disconnect(c,staff,access,cmd,rule!,ct);
            else if (cmd.Action is not ("status" or "policy"))
            {
                var target = (await MessengerProfiles(c,ct)).Single(p => p.Identity.Provider.ToString()==cmd.Provider);
                if (!await ApplyLink(http.RequestServices,c,access,target,cmd,ct))
                    throw new ClubFailure("stale");
            }
            var profiles = await MessengerProfiles(c,ct);
            await CommitWeb(tx,access,ct,cmd.Action=="policy");
            if (rule is not null)
                return Results.Json(new { policy=rule, channels=profiles.Select(p => new ChannelStatus(
                    p.Identity.Provider.ToString(),p.Confirmed,p.Pending,p.Expiry,p.Version,
                    p.Pending.HasValue && staff.Approvals is { HasClients:true })) });
            return Results.Json(new { channels=profiles.Select(p => new {
                provider=p.Identity.Provider.ToString(), confirmed=p.Confirmed, intent=p.Pending, expires=p.Expiry
            }) });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch { "denied"=>403, "stale"=>409, "limit"=>429, "unavailable"=>503, _=>400 });
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }
}
