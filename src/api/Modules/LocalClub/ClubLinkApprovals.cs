using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record LinkApproval(Guid Request,string InitData)
    {
        public override string ToString() => nameof(LinkApproval);
    }

    private sealed record LinkAddress(StandSessionSelection Session,Guid Venue,string Actor,
        StandExternalIdentity Identity,DateTimeOffset Expires)
    {
        public override string ToString() => nameof(LinkAddress);
    }

    // Concurrent devices have independent intents. Only PostgreSQL can decide
    // whether the original consent and D2 session are live.
    private readonly Dictionary<Guid,LinkAddress> linkAddresses = new();
    private int startingLinks;

    private async Task<bool> StartClientLink(NpgsqlConnection c,PostgresChannelConsent consent,
        StandSessionSelection session,Guid venue,MessengerProfile profile,MessengerRequest cmd,CancellationToken ct)
    {
        // Reserve capacity before persisting a new intent. Requests for the same
        // profile already hold LockProfile, including retries from the same device.
        var now=await Now(c,ct);
        lock (linkAddresses)
        {
            foreach (var key in linkAddresses.Where(p=>p.Value.Expires<=now).Select(p=>p.Key).ToArray())
                linkAddresses.Remove(key);
            if (profile.Pending is Guid id && linkAddresses.TryGetValue(id,out var prior))
                return prior.Session==session && prior.Venue==venue && prior.Identity==profile.Identity &&
                    prior.Actor==cmd.Actor && prior.Expires==profile.Expiry;
            if (linkAddresses.Count+startingLinks>=64) throw new ClubFailure("limit");
            startingLinks++;
        }
        try
        {
            var pending=await consent.BeginAsync(session,venue,cmd.Request!.Value,profile.Identity,ct);
            if (pending is not Guid intent) return false;
            var saved=(await MessengerProfiles(c,ct)).Single(p=>p.Identity==profile.Identity);
            if (saved.Pending!=intent || saved.Expiry is not { } expiry) return false;
            lock (linkAddresses) linkAddresses[intent]=new(session,venue,cmd.Actor,profile.Identity,expiry);
            return true;
        }
        finally
        {
            lock (linkAddresses) startingLinks--;
        }
    }

    private void ForgetLink(Guid intent)
    {
        lock (linkAddresses) linkAddresses.Remove(intent);
    }

    internal async Task<IResult> ApproveLinkIntent(HttpContext http,ClubRecoveryApprovals approvals,CancellationToken ct)
    {
        static IResult Denied() => Results.Json(new { error="denied" },statusCode:403);
        static IResult Invalid() => Results.Json(new { error="invalid" },statusCode:400);
        try
        {
            var headers=http.Request.Headers;
            if (headers.ContainsKey(ClubStaff.Header) || headers.ContainsKey(ClubStaff.Page) ||
                headers.ContainsKey(ClubChannelSignIn.Header) || headers.ContainsKey(ClubChannelPairs.Number) ||
                headers.ContainsKey(RecoveryHeader) || headers.ContainsKey(ClubSignIn.Header)) return Denied();
            var cmd=await http.Request.ReadFromJsonAsync<LinkApproval>(ApprovalJson,ct);
            if (cmd is null || cmd.Request==Guid.Empty || string.IsNullOrEmpty(cmd.InitData)) return Invalid();
            LinkAddress? address;
            lock (linkAddresses) address=linkAddresses.GetValueOrDefault(cmd.Request);
            if (address is null) return Denied();
            var id=address.Identity;
            var verifier=approvals.LinkVerifier(address.Session.Scope,address.Actor,id);
            if (verifier is null) return Denied();

            // Follow the same profile lock as consent, withdrawal and status reads.
            // The writer rechecks the signed subject, time, admission, session and
            // venue against the original intent and consumes it in one transaction.
            await using var c=await data.OpenConnectionAsync(ct);
            await using var tx=await c.BeginTransactionAsync(ct);
            await LockProfile(c,address.Session.Scope.AccountId,ct);
            lock (linkAddresses)
                if (linkAddresses.GetValueOrDefault(cmd.Request)!=address) return Denied();
            var writer=http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("channel_writer");
            var links=new PostgresChannelLinks(writer,verifier);
            if (!await links.ConfirmAsync(address.Session,address.Venue,cmd.Request,id.Provider,
                    id.InstallationId,cmd.InitData,ct)) return Denied();
            // Other starts for this profile cannot outlive a confirmed binding.
            lock (linkAddresses)
            {
                foreach (var key in linkAddresses.Where(p=>p.Value.Identity==id).Select(p=>p.Key).ToArray())
                    linkAddresses.Remove(key);
            }
            await tx.CommitAsync(ct);
            return Results.Json(new { accepted=true });
        }
        catch (JsonException) { return Invalid(); }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }
}
