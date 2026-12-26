using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

// A private, pre-provisioned installation set. Never take a route, key or
// subject map from an HTTP client. A configured run cannot self-approve.
internal sealed class ClubRecoveryApprovals
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Registration(string Provider,Guid Tenant,Guid Installation,string Key,
        Dictionary<long,Guid> Subjects, Dictionary<Guid,StaffSubject>? Accounts=null)
    {
        public override string ToString() => nameof(Registration);
    }

    private readonly StandChannelVerifier verifier;
    private sealed record ClientRoute(Guid Tenant,Guid Installation,Dictionary<Guid,StaffSubject> Accounts);
    private readonly Dictionary<string,ClientRoute> clients = new();

    internal bool HasClients => clients.Count!=0;

    // Only the pre-registered D2 assignment can ask this installation for a link.
    internal StandChannelVerifier? LinkVerifier(StandAccountScope account,string actor,StandExternalIdentity identity) =>
        clients.TryGetValue(identity.Provider.ToString(),out var route) && route.Tenant==account.TenantId &&
        route.Installation==identity.InstallationId && route.Accounts.TryGetValue(identity.SubjectId,out var target) &&
        target.Actor==actor && target.Account==account.AccountId ? verifier : null;

    internal bool CanStart(string provider) => clients.ContainsKey(provider);

    internal (StandVerifiedSignIn Proof,StaffSubject Target)? SignIn(string provider,string actor,
        Guid request,string launch,DateTimeOffset created,DateTimeOffset expires,DateTimeOffset now)
    {
        if (!clients.TryGetValue(provider,out var row) || now<created || now>=expires) return null;
        var proof=verifier.VerifySignIn(row.Tenant,request,Enum.Parse<StandIdentityProvider>(provider),
            row.Installation,launch);
        if (proof is null || proof.OccurredAt<created || proof.OccurredAt>now || now>=proof.ExpiresAt ||
            !row.Accounts.TryGetValue(proof.Identity.SubjectId,out var target) || target.Actor!=actor)
            return null;
        return (proof,target);
    }

    internal (StandRecoveryReview Proof,StaffSubject Target)? Review(string provider,Guid request,string launch,
        DateTimeOffset created,DateTimeOffset expires,DateTimeOffset now)
    {
        if (!clients.TryGetValue(provider,out var row) || now<created || now>=expires) return null;
        var proof=verifier.VerifyRecoveryReview(row.Tenant,request,Enum.Parse<StandIdentityProvider>(provider),
            row.Installation,launch);
        if (proof is null || proof.OccurredAt<created || proof.OccurredAt>now || now>=proof.ExpiresAt ||
            !row.Accounts.TryGetValue(proof.Identity.SubjectId,out var target) || target.Actor=="owner")
            return null;
        return (proof,target);
    }

    internal ClubRecoveryApprovals(string json)
    {
        var rows = JsonSerializer.Deserialize<Registration[]>(json,
            new JsonSerializerOptions { AllowDuplicateProperties=false });
        if (rows is not { Length: 1 or 2 } || rows.Any(r=>r is null) ||
            rows.Any(r=>r.Tenant!=rows[0].Tenant) || rows.Select(r=>r.Provider).Distinct().Count()!=rows.Length)
            throw new JsonException();
        var routes = new List<StandChannelInstallation>();
        foreach (var row in rows)
        {
            if (row.Provider is not ("Max" or "Telegram") || row.Key is not { Length:64 } ||
                !row.Key.All(char.IsAsciiHexDigit) || row.Subjects is not { Count:>0 })
                throw new JsonException();
            if (row.Accounts is { } accounts)
            {
                if (accounts.Count!=row.Subjects.Count || !row.Subjects.Values.All(accounts.ContainsKey) ||
                    accounts.Values.Any(a=>a is not { Actor:"admin" or "finance" or "coach" or "owner",Person:>0 } ||
                        a.Account==Guid.Empty) || accounts.Values.Select(a=>a.Account).Distinct().Count()!=accounts.Count ||
                    accounts.Values.Select(a=>(a.Actor,a.Person)).Distinct().Count()!=accounts.Count)
                    throw new JsonException();
                clients.Add(row.Provider,new(row.Tenant,row.Installation,accounts));
            }
            routes.Add(new(Enum.Parse<StandIdentityProvider>(row.Provider),row.Installation,row.Tenant,
                TimeSpan.FromMinutes(1),Convert.FromHexString(row.Key),row.Subjects));
        }
        verifier = new(routes);
    }

    internal bool Replaces(StandRecoveryReview review,Guid request,string launch,DateTimeOffset created,DateTimeOffset now)
    {
        var proof=verifier.VerifyClientReplacement(review.Tenant,request,review.Identity,launch);
        return proof is not null && created<=proof.OccurredAt && proof.OccurredAt<=now &&
            now<proof.ExpiresAt && now<review.ExpiresAt;
    }

    internal bool Registered(Guid tenant,StandExternalIdentity identity) => verifier.Registered(tenant,identity);

    internal StandVerifiedRecovery? Verify(Guid tenant, Guid request, StandExternalIdentity identity,
        string launch, DateTimeOffset created, DateTimeOffset expires, DateTimeOffset now)
    {
        if (now<created || now>=expires) return null;
        var proof=verifier.VerifyRecovery(tenant,request,identity,launch);
        // auth_date has second precision. The first valid tick is at or after
        // preview. Do not round the start of the user's consent backwards.
        return proof is not null && created<=proof.OccurredAt && proof.OccurredAt<=now &&
            now<proof.ExpiresAt ? proof : null;
    }
}

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RecoveryApproval(Guid Request, string InitData)
    {
        public override string ToString() => nameof(RecoveryApproval);
    }

    private static readonly JsonSerializerOptions ApprovalJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties=false, PropertyNameCaseInsensitive=false
    };

    // The channel may approve exactly one preview. It never issues a code or
    // receives a browser session. Only the original D2 view can finish it.
    internal async Task<IResult> ApproveRecovery(HttpContext http,ClubRecoveryApprovals approvals,CancellationToken ct)
    {
        static IResult Denied() => Results.Json(new { error="denied" },statusCode:403);
        static IResult Invalid() => Results.Json(new { error="invalid" },statusCode:400);
        try
        {
            if (http.Request.Headers.ContainsKey(ClubStaff.Header) || http.Request.Headers.ContainsKey(ClubStaff.Page))
                return Denied();
            var cmd=await http.Request.ReadFromJsonAsync<RecoveryApproval>(ApprovalJson,ct);
            if (cmd is null || cmd.Request==Guid.Empty || string.IsNullOrEmpty(cmd.InitData)) return Invalid();
            RecoveryAttempt entry;
            lock (recoveries)
            {
                if (!recoveries.TryGetValue(cmd.Request,out var current) || current.Proof is not null) return Denied();
                entry=current;
            }
            await using var c=await data.OpenConnectionAsync(ct);
            var now=await Now(c,ct);
            var proof=approvals.Verify(entry.Source.Scope.Scope.TenantId,cmd.Request,entry.Identity,
                cmd.InitData,entry.Created,entry.Expires,now);
            if (proof is null) return Denied();
            lock (recoveries)
            {
                // A concurrent cancellation, replacement or competing approval wins.
                if (!ReferenceEquals(recoveries.GetValueOrDefault(cmd.Request),entry)) return Denied();
                recoveries[cmd.Request]=entry with { Proof=proof };
            }
            return Results.Json(new { accepted=true });
        }
        catch (JsonException) { return Invalid(); }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }
}
