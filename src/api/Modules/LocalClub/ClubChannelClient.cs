using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ClientLogin(string Action,string Number,string Actor,string Provider,
        Guid? Request,string? InitData,bool? Confirmed)
    {
        public override string ToString() => nameof(ClientLogin);
        internal bool Valid => Number is { Length:8 } && Number[0]!='0' && Number.All(char.IsAsciiDigit) &&
            Actor is "owner" or "admin" or "coach" or "finance" && Provider is "Max" or "Telegram" &&
            Action switch
            {
                "start" => Request is null && InitData is null && Confirmed is null,
                "approve" => Request is { } id && id!=Guid.Empty && !string.IsNullOrEmpty(InitData) && Confirmed==true,
                _ => false
            };
    }

    // Only the private, registered client can reach this endpoint. Neither
    // step accepts browser handles or returns a session or an account ID.
    internal async Task<IResult> ClientSignIn(HttpContext http,ClubRecoveryApprovals approvals,
        ClubChannelSignIn channel,NpgsqlDataSource issuer,CancellationToken ct)
    {
        try
        {
            var h=http.Request.Headers;
            if (h.ContainsKey(ClubStaff.Header) || h.ContainsKey(ClubStaff.Page) ||
                h.ContainsKey(ClubChannelSignIn.Header) || h.ContainsKey(ClubChannelPairs.Number) ||
                h.ContainsKey(RecoveryHeader) || h.ContainsKey(ClubSignIn.Header))
                throw new ClubFailure("denied");
            var cmd=await http.Request.ReadFromJsonAsync<ClientLogin>(ApprovalJson,ct);
            if (cmd is not { Valid:true }) throw new ClubFailure("invalid");
            var pair=channel.Pairs.Preview(cmd.Number,cmd.Actor,cmd.Provider);
            if (!approvals.CanStart(cmd.Provider) ||
                channel.Policy(cmd.Provider,cmd.Actor)==ClubChannelSignIn.Mode.Disabled)
                throw new ClubFailure("denied");
            if (cmd.Action=="start")
                return Results.Json(new { request=pair.Request,notBefore=pair.NotBefore,expires=pair.Expires });
            if (pair.Request!=cmd.Request) throw new ClubFailure("stale");

            await using var c=await issuer.OpenConnectionAsync(ct);
            var now=await Now(c,ct);
            var (signed,target)=approvals.SignIn(cmd.Provider,cmd.Actor,pair.Request,cmd.InitData!,
                pair.NotBefore,pair.Expires,now) ?? throw new ClubFailure("denied");

            // Check D2 and the confirmed link through the same admission path as
            // login. Roll back this provisional admission even on success.
            await using var tx=await c.BeginTransactionAsync(ct);
            await Bind(c,target.Actor,ct);
            await LockIssuance(c,false,ct);
            await using (var via=Query(c,"SELECT set_config('club.opened_via',$1,true)",cmd.Provider))
                await via.ExecuteNonQueryAsync(ct);
            var (device,view)=await IssueStaff(c,target,ct);
            var access=await Admit(tx,device,view,ct);
            var (version,revision)=await ReadClientBinding(c,access,target,signed,ct);
            await RequireLoginRevision(c,channel.Revision,ct);
            await RequireWebAccess(tx,access,ct,false);
            var proof=new ClubChannelSignIn.ClientProof(access.Scope,access.Stamp,target,version,signed,now,
                pair.NotBefore,revision);
            if (!proof.Current(await Now(c,ct))) throw new ClubFailure("stale");
            await tx.RollbackAsync(ct);
            channel.Pairs.Approve(cmd.Number,proof);
            return Results.Json(new { accepted=true });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch
            {
                "denied"=>403,"stale"=>409,"limit"=>429,_=>400
            });
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }

    private static async Task<(Guid Version,Guid? Revision)> ReadClientBinding(NpgsqlConnection c,
        VenueAccess access,StaffSubject target,StandVerifiedSignIn signed,CancellationToken ct)
    {
        if (access.Scope.SubjectId!=target.Account || access.Scope.Scope.TenantId!=signed.Tenant)
            throw new ClubFailure("denied");
        await LockProfile(c,target.Account,ct);
        var profile=(await MessengerProfiles(c,ct)).Single(p=>p.Identity.Provider==signed.Identity.Provider);
        if (!profile.Confirmed || profile.Identity!=signed.Identity || profile.Version is not Guid version)
            throw new ClubFailure("denied");

        // Owner credentials cannot be reissued in this installation. Other
        // roles, including a linked secondary assignment, use the primary
        // credential revision. No recovery permission or code is requested.
        if (target.Actor=="owner") return (version,null);
        await using var q=Query(c,"SELECT DISTINCT stamp FROM club.recovery_roles() WHERE primary_code");
        await using var r=await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
        var revision=r.GetGuid(0);
        if (revision==Guid.Empty || await r.ReadAsync(ct)) throw new ClubFailure("denied");
        return (version,revision);
    }

    // The browser has already consumed this attempt. All checks now run
    // inside the transaction that opens its *own* D2 session.
    private static async Task CheckClientSignIn(NpgsqlTransaction tx,VenueAccess access,
        ClubChannelSignIn.ClientProof proof,CancellationToken ct)
    {
        if (access.Scope!=proof.Profile || access.Stamp!=proof.Stamp ||
            !proof.Current(await Now(tx.Connection!,ct))) throw new ClubFailure("denied");
        var current=await ReadClientBinding(tx.Connection!,access,proof.Target,proof.Launch,ct);
        if (current!=(proof.Version,proof.CodeRevision)) throw new ClubFailure("denied");
    }
}
