using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MessengerRequest(string Actor, string Action, string? Provider, Guid? Request, Guid? Intent);

internal sealed partial class ClubStore
{
    private sealed record MessengerProfile(StandExternalIdentity Identity, long User, bool Confirmed,
        Guid? Pending, Guid? Request, DateTimeOffset? Start, DateTimeOffset? Expiry);

    private static async Task<MessengerProfile[]> MessengerProfiles(NpgsqlConnection c, CancellationToken ct)
    {
        var result = new List<MessengerProfile>();
        await using var q = Query(c,"SELECT * FROM club.link_status()");
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var provider = Enum.Parse<StandIdentityProvider>(r.GetString(0));
            result.Add(new(new(provider,r.GetGuid(1),r.GetGuid(2)),r.GetInt64(3),r.GetBoolean(4),
                r.IsDBNull(5) ? null : r.GetGuid(5), r.IsDBNull(6) ? null : r.GetGuid(6),
                r.IsDBNull(7) ? null : new DateTimeOffset(r.GetDateTime(7)),
                r.IsDBNull(8) ? null : new DateTimeOffset(r.GetDateTime(8))));
        }
        if (result.Count!=2 || result[0].Identity.Provider!=StandIdentityProvider.Max ||
            result[1].Identity.Provider!=StandIdentityProvider.Telegram) throw new ClubFailure("denied");
        return result.ToArray();
    }

    // LocalClub 4 simulates a separate launch. No bot keys, external IDs or
    // raw launches enter or leave HTTP. A test link cannot authorize sign-in.
    private static async Task<bool> ApplyLink(IServiceProvider services, NpgsqlConnection c,
        VenueAccess access, MessengerProfile profile, MessengerRequest command, CancellationToken ct)
    {
        var session = new StandSessionSelection(access.Session,new(access.Scope.Scope.TenantId,access.Scope.SubjectId));
        var venue = access.Scope.Scope.VenueId!.Value;
        var id = profile.Identity;
        var token = RandomNumberGenerator.GetBytes(32);
        var route = new StandChannelInstallation(id.Provider,id.InstallationId,session.Scope.TenantId,
            TimeSpan.FromMinutes(1),token,new Dictionary<long,Guid> { [profile.User]=id.SubjectId });
        var verifier = new StandChannelVerifier([route]);
        var consent = new PostgresChannelConsent(services.GetRequiredKeyedService<NpgsqlDataSource>("channel_consent"),
            verifier,TimeSpan.FromMinutes(5));
        if (profile.Confirmed) return false;
        if (command.Action=="start")
        {
            if (profile.Pending.HasValue && profile.Request!=command.Request) return false;
            return await consent.BeginAsync(session,venue,command.Request!.Value,id,ct) is not null;
        }
        if (profile.Pending is not Guid intent || command.Intent!=intent) return false;
        if (command.Action=="withdraw") return await consent.WithdrawAsync(session,venue,intent,ct);
        if (command.Action!="simulate" || profile.Start is not { } start) return false;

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
        var issued = now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var user = JsonSerializer.Serialize(new { id=profile.User });
        var fields = $"auth_date={issued}\nstart_param={intent:N}\nuser={user}";
        var key = HMACSHA256.HashData("WebAppData"u8,token);
        var hash = Convert.ToHexString(HMACSHA256.HashData(key,Encoding.UTF8.GetBytes(fields)));
        var launch = $"auth_date={issued}&start_param={intent:N}&user={Uri.EscapeDataString(user)}&hash={hash}";
        var links = new PostgresChannelLinks(services.GetRequiredKeyedService<NpgsqlDataSource>("channel_writer"),verifier);
        return await links.ConfirmAsync(session,venue,intent,id.Provider,id.InstallationId,launch,ct);
    }

    internal async Task<IResult> MessengerLinks(HttpContext http, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<MessengerRequest>(ct);
            if (cmd is null || cmd.Actor is not ("coach" or "admin" or "finance" or "owner") ||
                cmd.Action switch
                {
                    "status" => cmd.Provider is not null || cmd.Intent.HasValue || cmd.Request.HasValue,
                    "start" => !cmd.Request.HasValue || cmd.Request==Guid.Empty || cmd.Intent.HasValue,
                    "withdraw" or "simulate" => !cmd.Intent.HasValue || cmd.Intent==Guid.Empty || cmd.Request.HasValue,
                    _ => true
                } || cmd.Action!="status" && cmd.Provider is not ("Telegram" or "Max"))
                throw new ClubFailure("invalid");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var access = await BindWeb(tx,cmd.Actor,http,ct) ?? throw new ClubFailure("denied");
            // Include status reads after closing and reopening a dialog while a
            // writer is in flight. Keep D2 row locks until we have the final state.
            await using var gate = Query(c,"SELECT pg_advisory_xact_lock(hashtextextended('club:profile:'||$1,0))",
                access.Scope.SubjectId.ToString("D"));
            await gate.ExecuteNonQueryAsync(ct);
            if (cmd.Action!="status")
            {
                var target = (await MessengerProfiles(c,ct)).Single(p => p.Identity.Provider.ToString()==cmd.Provider);
                if (!await ApplyLink(http.RequestServices,c,access,target,cmd,ct))
                    throw new ClubFailure("stale");
            }
            var profiles = await MessengerProfiles(c,ct);
            await CommitWeb(tx,access,ct);
            return Results.Json(new { channels=profiles.Select(p => new {
                provider=p.Identity.Provider.ToString(), confirmed=p.Confirmed, intent=p.Pending, expires=p.Expiry
            }) });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch { "denied"=>403, "stale"=>409, _=>400 });
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }
}
