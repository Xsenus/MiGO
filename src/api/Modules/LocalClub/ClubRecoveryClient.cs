using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    // Private client only. A verified launch identifies the account. The application
    // must keep its continuation separate from the public start parameter.
    private const string RecoveryHeader = "X-Club-Recovery";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ClientCommand(string Action,string? Provider,Guid? Request,string? InitData,bool? Confirmed)
    {
        public override string ToString() => nameof(ClientCommand);

        internal bool Valid(bool ticket) => Action switch
        {
            "start" => !ticket && Provider is "Max" or "Telegram" && Request is null && InitData is null && Confirmed is null,
            "review" => !ticket && Provider is null && Request.HasValue && !string.IsNullOrEmpty(InitData) && Confirmed is null,
            "replace" => ticket && Provider is null && Request.HasValue && !string.IsNullOrEmpty(InitData) && Confirmed==true,
            "cancel" => ticket && Provider is null && Request.HasValue && InitData is null && Confirmed is null,
            _ => false
        };
    }

    private sealed record ClientReview(Guid Ticket,StandRecoveryReview Proof,StaffSubject Target,
        BookingSelection Scope,PostgresVenueAuthority.VenueStamp Stamp,int Policy,Guid Link,ReissueMember[] Roles,Guid Primary)
    {
        public override string ToString() => nameof(ClientReview);
    }

    private sealed record ClientStep(string Provider,DateTimeOffset Created,DateTimeOffset Expires,ClientReview? Review);
    private readonly Dictionary<Guid,ClientStep> clientSteps = new();

    private Guid NextStep(ClientStep step)
    {
        lock (clientSteps)
        {
            foreach (var key in clientSteps.Where(p=>p.Value.Expires<=step.Created).Select(p=>p.Key).ToArray())
                clientSteps.Remove(key);
            if (clientSteps.Count>=64) throw new ClubFailure("limit");
            var id=Guid.NewGuid();
            clientSteps.Add(id,step);
            return id;
        }
    }

    private ClientStep TakeStep(Guid request,Guid ticket,bool review,DateTimeOffset now)
    {
        lock (clientSteps)
        {
            if (!clientSteps.TryGetValue(request,out var step) || review!=(step.Review is null) ||
                step.Review is { } prior && prior.Ticket!=ticket) throw new ClubFailure("denied");
            // Only one attempt, including a failed signature, stale decision or lost reply.
            clientSteps.Remove(request);
            if (now<step.Created || now>=step.Expires) throw new ClubFailure("stale");
            return step;
        }
    }

    internal async Task<IResult> ClientRecovery(HttpContext http,ClubStaff staff,ClubRecoveryApprovals approvals,
        NpgsqlDataSource issuer,CancellationToken ct)
    {
        try
        {
            var headers=http.Request.Headers;
            if (headers.ContainsKey(ClubStaff.Header) || headers.ContainsKey(ClubStaff.Page) ||
                headers.ContainsKey(ClubChannelSignIn.Header) || headers.ContainsKey(ClubChannelPairs.Number))
                throw new ClubFailure("denied");
            var cmd=await http.Request.ReadFromJsonAsync<ClientCommand>(ApprovalJson,ct);
            if (cmd is null || !cmd.Valid(headers.ContainsKey(RecoveryHeader))) throw new ClubFailure("invalid");
            await using var c=await issuer.OpenConnectionAsync(ct);
            var now=await Now(c,ct);
            if (cmd.Action=="start")
            {
                if (!approvals.CanStart(cmd.Provider!)) throw new ClubFailure("denied");
                var end=now.AddMinutes(1);
                var first=NextStep(new(cmd.Provider!,now,end,null));
                return Results.Json(new { request=first,expires=end });
            }

            var request=cmd.Request!.Value;
            var step=TakeStep(request,ClubStaff.Token(http,RecoveryHeader),cmd.Action=="review",now);
            if (cmd.Action=="cancel") return Results.Json(new { cancelled=true });
            var prior=step.Review;
            StandRecoveryReview proof;
            StaffSubject target;
            if (prior is null)
            {
                (proof,target)=approvals.Review(step.Provider,request,cmd.InitData!,step.Created,step.Expires,now)
                    ?? throw new ClubFailure("denied");
            }
            else
            {
                if (!approvals.Replaces(prior.Proof,request,cmd.InitData!,step.Created,now))
                    throw new ClubFailure("denied");
                (proof,target)=(prior.Proof,prior.Target);
            }

            // Same D2 checks and RLS as the staff portal, without opening a browser
            // device. Review rolls back. Replacement commits only with this internal
            // authorization and every old device revoked by club.recover_code.
            await using var tx=await c.BeginTransactionAsync(ct);
            await Bind(c,target.Actor,ct);
            await LockIssuance(c,prior is not null,ct);
            await using (var via=Query(c,"SELECT set_config('club.opened_via',$1,true)",step.Provider))
                await via.ExecuteNonQueryAsync(ct);
            var (device,view)=await IssueStaff(c,target,ct);
            var access=await Admit(tx,device,view,ct);
            if (access.Scope.SubjectId!=target.Account || access.Scope.Scope.TenantId!=proof.Tenant)
                throw new ClubFailure("denied");
            var policy=await RecoveryPolicy(c,access,null,ct);
            if (!policy.Allowed) throw new ClubFailure("denied");
            await LockProfile(c,target.Account,ct);
            var profile=(await MessengerProfiles(c,ct)).Single(p=>p.Identity.Provider==proof.Identity.Provider);
            if (!profile.Confirmed || profile.Identity!=proof.Identity || profile.Version is not Guid version)
                throw new ClubFailure("denied");
            var (roles,primary)=await RecoveryRoles(c,staff,access,target.Actor,ct);
            var current=await Now(c,ct);
            var expires=step.Expires<proof.ExpiresAt ? step.Expires : proof.ExpiresAt;
            if (current<now || current>=expires) throw new ClubFailure("stale");
            if (prior is not null)
            {
                if (prior.Scope!=access.Scope || prior.Stamp!=access.Stamp || prior.Policy!=policy.Revision ||
                    prior.Link!=version || prior.Primary!=primary || !prior.Roles.SequenceEqual(roles))
                    throw new ClubFailure("stale");
                return await FinishRecovery(tx,access,step.Provider,version,policy.Revision,primary,expires,ct);
            }
            await RequireWebAccess(tx,access,ct,false);
            await tx.RollbackAsync(ct);
            var ticket=new Guid(RandomNumberGenerator.GetBytes(16));
            var review=new ClientReview(ticket,proof,target,access.Scope,access.Stamp,policy.Revision,version,roles,primary);
            var next=NextStep(new(step.Provider,current,expires,review));
            http.Response.Headers[RecoveryHeader]=ticket.ToString("N");
            var members=roles.Select(r=>new {role=r.Subject.Actor,enabled=r.Enabled});
            return Results.Json(new { request=next,notBefore=current,expires,members });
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
