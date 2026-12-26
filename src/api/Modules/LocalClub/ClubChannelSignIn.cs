using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

// One instance per effective login policy revision, scoped to this LocalClub.
internal sealed class ClubChannelSignIn
{
    internal int Revision { get; init; }
    internal ClubChannelPairs Pairs { get; } = new(TimeProvider.System);
    internal const string Header = "X-Club-Channel";
    internal abstract record Approval(BookingSelection Profile, PostgresVenueAuthority.VenueStamp Stamp,
        StaffSubject Target, Guid Version, StandVerifiedSignIn Launch, DateTimeOffset Created)
    {
        internal bool Current(DateTimeOffset now) =>
            Launch.OccurredAt <= Created && Created <= now && now < Launch.ExpiresAt &&
            now-Launch.OccurredAt < TimeSpan.FromMinutes(1) && this switch
            {
                Proof => Created < Launch.OccurredAt.AddSeconds(1),
                ClientProof client => client.NotBefore <= Launch.OccurredAt,
                _ => false
            };
    }

    internal sealed record Proof(BookingSelection Profile, PostgresVenueAuthority.VenueStamp Stamp,
        Guid Session, Guid Device, Guid View, StaffSubject Target, Guid Version, StandVerifiedSignIn Launch, DateTimeOffset Created)
        : Approval(Profile,Stamp,Target,Version,Launch,Created)
    {
        public override string ToString() => nameof(Proof);
    }

    internal sealed record ClientProof(BookingSelection Profile, PostgresVenueAuthority.VenueStamp Stamp,
        StaffSubject Target, Guid Version, StandVerifiedSignIn Launch, DateTimeOffset Created,
        DateTimeOffset NotBefore, Guid? CodeRevision) : Approval(Profile,Stamp,Target,Version,Launch,Created)
    {
        public override string ToString() => nameof(ClientProof);
    }

    internal enum Mode { Disabled, Code, Linked }
    private readonly Dictionary<(string Provider,string Actor),Mode> allowed = new();
    private readonly Dictionary<Guid,Proof> pending = new();

    internal ClubChannelSignIn(string json)
    {
        var pairs = JsonSerializer.Deserialize<string[]>(json);
        if (pairs is not { Length: >0 and <=8 }) throw new JsonException();
        foreach (var pair in pairs)
        {
            var rule = pair?.Split('/');
            if (rule is not ["Max" or "Telegram","coach" or "admin" or "finance" or "owner","code" or "linked"] ||
                !allowed.TryAdd((rule[0],rule[1]),rule[2]=="code" ? Mode.Code : Mode.Linked))
                throw new JsonException();
        }
    }

    internal Mode Policy(string provider, string actor) => allowed.GetValueOrDefault((provider,actor));

    internal Guid Publish(Proof proof)
    {
        if (Policy(proof.Launch.Identity.Provider.ToString(),proof.Target.Actor)==Mode.Disabled ||
            proof.Launch.Tenant != proof.Profile.Scope.TenantId || !proof.Current(proof.Created))
            throw new ClubFailure("denied");
        lock (pending)
        {
            foreach (var pair in pending.Where(p => p.Value.Launch.ExpiresAt <= proof.Created).ToArray())
                pending.Remove(pair.Key);
            if (pending.Count >= 64) throw new ClubFailure("limit");
            var handle = new Guid(RandomNumberGenerator.GetBytes(16));
            pending.Add(handle,proof);
            return handle;
        }
    }

    internal Approval Take(Guid handle,string? number=null)
    {
        if (number is not null) return Pairs.Take(number,handle);
        // A failed code, refusal, cancellation or lost response still consumes this attempt.
        lock (pending)
            return pending.Remove(handle,out var proof) ? proof : throw new ClubFailure("denied");
    }
}

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ChannelStart(string Actor, string Provider, Guid Version);

    // Simulate the messenger on an already authenticated device. The client
    // cannot supply an account, installation, external user or signed payload.
    internal async Task<IResult> StartChannelSignIn(HttpContext http, ClubChannelSignIn channel, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<ChannelStart>(ct);
            if (cmd is null || cmd.Version == Guid.Empty || channel.Policy(cmd.Provider,cmd.Actor)==ClubChannelSignIn.Mode.Disabled)
                throw new ClubFailure("denied");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var access = await BindWeb(tx,cmd.Actor,http,ct) ?? throw new ClubFailure("denied");
            await LockProfile(c,access.Scope.SubjectId,ct);
            var profile = (await MessengerProfiles(c,ct)).Single(p => p.Identity.Provider.ToString()==cmd.Provider);
            if (!profile.Confirmed || profile.Version != cmd.Version) throw new ClubFailure("denied");
            await using var current = Query(c,"SELECT club.staff_id()");
            if (await current.ExecuteScalarAsync(ct) is not int person || person<=0) throw new ClubFailure("denied");
            var target = new StaffSubject(cmd.Actor,person,access.Scope.SubjectId);
            var tenant = access.Scope.Scope.TenantId;
            var id = profile.Identity;
            var number = http.Request.Headers[ClubChannelPairs.Number].ToString();
            var challenge = number.Length==0 ? Guid.NewGuid() : channel.Pairs.Challenge(number,cmd.Actor,cmd.Provider);
            var token = RandomNumberGenerator.GetBytes(32);
            var verifier = new StandChannelVerifier([new(id.Provider,id.InstallationId,tenant,
                TimeSpan.FromMinutes(1),token,new Dictionary<long,Guid> { [profile.User]=id.SubjectId })]);
            var now = await Now(c,ct);
            var launch = SimulateLaunch(token,profile.User,now,$"signin_{challenge:N}");
            var signed = verifier.VerifySignIn(tenant,challenge,id.Provider,id.InstallationId,launch);
            if (signed is null || signed.Identity != id) throw new ClubFailure("denied");
            await CommitWeb(tx,access,ct);
            var proof = new ClubChannelSignIn.Proof(access.Scope,access.Stamp,access.Session,
                ClubStaff.Token(http,ClubStaff.Header),ClubStaff.Token(http,ClubStaff.Page),target,cmd.Version,signed,now);
            if (number.Length!=0) channel.Pairs.Approve(number,proof);
            else http.Response.Headers[ClubChannelSignIn.Header] = channel.Publish(proof).ToString("N");
            return Results.Json(new { signedIn=false });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch { "limit"=>429,"denied"=>403,"stale"=>409,_=>400 });
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }

    private static async Task RequireChannelDevice(NpgsqlTransaction tx, ClubChannelSignIn.Proof proof, CancellationToken ct)
    {
        // The device handle selects a single row under RLS. Its internal D2
        // session ID is distinct and must match the one at approval.
        var source = await Admit(tx,proof.Device,proof.View,ct);
        if (source.Session!=proof.Session || source.Scope!=proof.Profile || source.Stamp!=proof.Stamp)
            throw new ClubFailure("denied");
    }

    private static async Task CheckChannelSource(NpgsqlTransaction tx, ClubChannelSignIn.Proof proof,
        StaffSubject target, CancellationToken ct)
    {
        if (proof.Target!=target || proof.Profile.SubjectId!=target.Account) throw new ClubFailure("denied");
        var c = tx.Connection!;
        await Bind(c,target.Actor,ct);
        await RequireChannelDevice(tx,proof,ct);
        await LockProfile(c,target.Account,ct);
        if (!(await MessengerProfiles(c,ct)).Any(p => p.Confirmed && p.Version==proof.Version &&
                p.Identity==proof.Launch.Identity) || !proof.Current(await Now(c,ct)))
            throw new ClubFailure("denied");
    }
}
