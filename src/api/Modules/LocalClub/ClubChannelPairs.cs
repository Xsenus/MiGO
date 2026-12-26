using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.LocalClub;

// A public request number is safe to show. It never suffices to sign in.
// Only the asking browser gets the private handle, in a short-lived HttpOnly cookie.
internal sealed class ClubChannelPairs(TimeProvider time)
{
    internal const string Number = "X-Club-Pair";
    private sealed record Slot(Guid Device, Guid Challenge, string Actor, string Provider,
        DateTimeOffset Created, DateTimeOffset Expires, ClubChannelSignIn.Approval? Approval);

    private readonly Dictionary<string,Slot> slots = new(StringComparer.Ordinal);

    internal (Guid Device,string Number,DateTimeOffset Expires) Open(string actor,string provider,Guid previous)
    {
        lock (slots)
        {
            var now = time.GetUtcNow();
            foreach (var item in slots.Where(x => x.Value.Expires<=now || x.Value.Device==previous).ToArray())
                slots.Remove(item.Key);
            if (slots.Count>=64) throw new ClubFailure("limit");
            var device = new Guid(RandomNumberGenerator.GetBytes(16));
            var slot = new Slot(device,Guid.NewGuid(),actor,provider,now,now.AddMinutes(2),null);
            string number;
            do number = RandomNumberGenerator.GetInt32(10000000,100000000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            while (!slots.TryAdd(number,slot));
            return (device,number,slot.Expires);
        }
    }

    private Slot Active(string number)
    {
        var now = time.GetUtcNow();
        if (!slots.TryGetValue(number,out var slot) || now<slot.Created || now>=slot.Expires)
            throw new ClubFailure("stale");
        return slot;
    }

    internal Guid Challenge(string number,string actor,string provider) => Preview(number,actor,provider).Request;

    internal (Guid Request,DateTimeOffset NotBefore,DateTimeOffset Expires) Preview(string number,string actor,string provider)
    {
        lock (slots)
        {
            var slot = Active(number);
            if (slot.Actor!=actor || slot.Provider!=provider || slot.Approval is not null) throw new ClubFailure("stale");
            return (slot.Challenge,slot.Created,slot.Expires);
        }
    }

    internal void Approve(string number,ClubChannelSignIn.Approval proof)
    {
        lock (slots)
        {
            var slot = Active(number);
            var signed = proof.Launch;
            if (slot.Approval is not null || signed.Challenge!=slot.Challenge || proof.Created<slot.Created ||
                proof is ClubChannelSignIn.ClientProof client && client.NotBefore!=slot.Created ||
                signed.Identity.Provider.ToString()!=slot.Provider || proof.Target.Actor!=slot.Actor ||
                signed.Tenant!=proof.Profile.Scope.TenantId || !proof.Current(time.GetUtcNow()))
                throw new ClubFailure("stale");
            var end = slot.Expires<signed.ExpiresAt ? slot.Expires : signed.ExpiresAt;
            slots[number] = slot with { Expires=end, Approval=proof with { Launch=signed with { ExpiresAt=end } } };
        }
    }

    internal ClubChannelSignIn.Approval Take(string number,Guid device)
    {
        lock (slots)
        {
            var slot = Active(number);
            if (device==Guid.Empty || slot.Device!=device) throw new ClubFailure("stale");
            if (slot.Approval is null) throw new ClubFailure("waiting");
            slots.Remove(number);
            return slot.Approval;
        }
    }

    internal void Cancel(string number,Guid device)
    {
        lock (slots)
            if (device!=Guid.Empty && slots.TryGetValue(number,out var slot) && slot.Device==device)
                slots.Remove(number);
    }
}

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record PairRequest(string Actor,string Provider);

    internal static async Task<IResult> PairChannel(HttpContext http,ClubChannelSignIn channel,CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<PairRequest>(ct);
            if (cmd is null) throw new ClubFailure("invalid");
            var mode = channel.Policy(cmd.Provider,cmd.Actor);
            if (mode==ClubChannelSignIn.Mode.Disabled) throw new ClubFailure("denied");
            var previous = ClubStaff.Token(http,ClubChannelSignIn.Header);
            if (http.Request.Headers.TryGetValue(ClubChannelPairs.Number,out var cancel))
            {
                channel.Pairs.Cancel(cancel.ToString(),previous);
                return Results.Json(new { cancelled=true });
            }
            if (http.Request.Headers.ContainsKey(ClubStaff.Header) || http.Request.Headers.ContainsKey(ClubStaff.Page))
                throw new ClubFailure("denied");
            var pair = channel.Pairs.Open(cmd.Actor,cmd.Provider,previous);
            http.Response.Headers[ClubChannelSignIn.Header] = pair.Device.ToString("N");
            return Results.Json(new { number=pair.Number, expires=pair.Expires, code=mode==ClubChannelSignIn.Mode.Code });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error=e.Code },statusCode:e.Code switch { "limit"=>429,"denied"=>403,_=>400 });
        }
    }
}
