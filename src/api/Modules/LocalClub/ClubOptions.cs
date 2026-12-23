using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ClubChoices(
    [property: JsonRequired] bool Email, [property: JsonRequired] bool Sms, [property: JsonRequired] bool RequireCode,
    [property: JsonRequired] bool LocalPay, [property: JsonRequired] bool YooKassa, [property: JsonRequired] bool TBank)
{
    internal string[] Providers => [.. new[] { LocalPay ? "local" : null, YooKassa ? "yookassa" : null,
        TBank ? "tbank" : null }.OfType<string>()];

    internal string Payment(string? requested)
    {
        // Old local test clients only ever consented to the original simulator.
        var provider = requested ?? "local";
        return Providers.Contains(provider) ? provider : throw new ClubFailure("stale");
    }
}

internal sealed record ClubPolicy(int Revision, int Access, ClubChoices Choices);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record OptionsRequest(string Action, string Actor, Guid? Run, int? Revision, Guid? Key,
    ClubChoices? Choices, string? Method, Guid? Challenge, string? Code);

internal sealed partial class ClubStore
{
    private static async Task<ClubPolicy> Policy(NpgsqlConnection c, ClubSite site, bool write, CancellationToken ct)
    {
        // Serialize a change of options against admissions and new charges, not against other customers.
        var guard = write ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
        await using (var gate = Query(c, $"SELECT {guard}(hashtextextended($1,0))",site.Lock("options")))
            await gate.ExecuteNonQueryAsync(ct);
        await using var q = Query(c, """
            SELECT revision,access_version,email,sms,require_code,local_pay,yookassa,tbank FROM club.options
            WHERE tenant=$1 AND venue=$2 ORDER BY revision DESC LIMIT 1
            """,site.Tenant,site.Venue);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
        return new(r.GetInt32(0), r.GetInt32(1), new(r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4),
            r.GetBoolean(5), r.GetBoolean(6), r.GetBoolean(7)));
    }

    private static async Task<(ClubChoices,VenueAccess?)> BindProfile(NpgsqlTransaction tx, string actor, HttpContext http, CancellationToken ct)
    {
        var admission = await BindWeb(tx, actor, http, ct);
        var policy = await Policy(tx.Connection!, ClubSite.Home, false, ct);
        if (actor is "player" or "guest")
        {
            var ticket = http.RequestServices.GetRequiredService<ClubSignIn>().Find(
                http.Request.Headers[ClubSignIn.Header].ToString(), policy.Access);
            if (ticket?.Actor == actor)
                admission = await AdmitClient(tx,ticket.Device,ct);
            else if (policy.Choices.RequireCode)
                throw new ClubFailure("denied");
        }
        return (policy.Choices,admission);
    }

    private static async Task<ClubPolicy> Save(NpgsqlConnection c, ClubPolicy current, OptionsRequest cmd, CancellationToken ct)
    {
        if (cmd.Actor != "owner") throw new ClubFailure("denied");
        if (cmd.Key is not Guid key || key == Guid.Empty || cmd.Revision is not > 0 ||
            cmd.Choices is not { } x || !(x.Email || x.Sms)) throw new ClubFailure("invalid");
        await using var replay = Query(c, """
            SELECT revision-1=$2 AND email=$3 AND sms=$4 AND require_code=$5 AND local_pay=$6 AND yookassa=$7 AND tbank=$8
            FROM club.options WHERE tenant=1 AND venue=1 AND staff_id=club.staff_id() AND request_id=$1
            """, key, cmd.Revision.Value, x.Email, x.Sms, x.RequireCode, x.LocalPay, x.YooKassa, x.TBank);
        if (await replay.ExecuteScalarAsync(ct) is bool same)
            return same ? current : throw new ClubFailure("invalid");
        if (cmd.Revision != current.Revision) throw new ClubFailure("stale");
        var old = current.Choices;
        var changed = x.Email != old.Email || x.Sms != old.Sms || x.RequireCode != old.RequireCode;
        var next = new ClubPolicy(current.Revision + 1, current.Access + (changed ? 1 : 0), x);
        await using var insert = Query(c, """
            INSERT INTO club.options(tenant,venue,actor,revision,access_version,request_id,email,sms,require_code,local_pay,yookassa,tbank)
            VALUES(1,1,club.actor(),$1,$2,$3,$4,$5,$6,$7,$8,$9)
            """, next.Revision, next.Access, key, x.Email, x.Sms, x.RequireCode, x.LocalPay, x.YooKassa, x.TBank);
        await insert.ExecuteNonQueryAsync(ct);
        return next;
    }

    internal async Task<IResult> Options(HttpContext http, ClubSignIn auth, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<OptionsRequest>(ct);
            if (cmd?.Actor is not ("owner" or "player" or "guest")) throw new ClubFailure("denied");
            if (cmd.Action != "read" && cmd.Run != run) throw new ClubFailure("reset");
            var token = http.Request.Headers[ClubSignIn.Header].ToString();
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var visitor = cmd.Actor != "owner" && cmd.Action is "read" or "logout";
            var admission = await BindWeb(tx, visitor ? "visitor" : cmd.Actor, http, ct);
            var p = await Policy(c, ClubSite.Home, cmd.Action == "save", ct);
            var previous = auth.Find(token,p.Access);
            string? signedIn = null;
            ClubSignIn.Ticket? ticket = null;
            async Task ClosePrevious()
            {
                if (previous is null) return;
                await using var close = Query(c,"SELECT club.d2_client_close($1)",previous.Device);
                await close.ExecuteNonQueryAsync(ct);
            }
            Guid? challenge = null;
            string? inbox = null;
            switch (cmd.Action)
            {
                case "read":
                    if (visitor && previous is not null)
                    {
                        try
                        {
                            admission = await AdmitClient(tx,previous.Device,ct);
                            signedIn = previous.Actor;
                        }
                        catch (ClubFailure e) when (e.Code=="denied")
                        {
                            // This public page also serves signed-out clients.
                            // No user data may be returned on an expired ticket.
                        }
                    }
                    break;
                case "save":
                    p = await Save(c, p, cmd, ct);
                    break;
                case "start" when cmd.Actor != "owner":
                    if (cmd.Revision != p.Revision) throw new ClubFailure("stale");
                    if (!(cmd.Method == "email" && p.Choices.Email || cmd.Method == "sms" && p.Choices.Sms))
                        throw new ClubFailure("denied");
                    (challenge, inbox) = auth.Start(cmd.Actor, p.Access);
                    break;
                case "verify" when cmd.Actor != "owner" && cmd.Challenge is Guid id && cmd.Code is { Length: 6 }:
                    // Consume the challenge once. Rotate the previous ticket only
                    // after D2 accepts the new one on this same connection.
                    ticket = auth.Verify(cmd.Actor,p.Access,id,cmd.Code);
                    await ClosePrevious();
                    await using (var issue = Query(c,"SELECT club.d2_client_open($1,$2)",ticket.Device,p.Access))
                        if (await issue.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("denied");
                    admission = await AdmitClient(tx,ticket.Device,ct);
                    signedIn = ticket.Actor;
                    break;
                case "cancel" when cmd.Actor != "owner" && cmd.Challenge is Guid pending:
                    auth.Cancel(cmd.Actor, pending);
                    break;
                case "logout" when visitor:
                    await ClosePrevious();
                    break;
                default: throw new ClubFailure("invalid");
            }
            var players = visitor ? (await Profiles(c, ct)).Where(p => p != "coach").ToArray() : null;
            await CommitWeb(tx,admission,ct);
            if (ticket is not null)
                http.Response.Headers[ClubSignIn.Header] = auth.Publish(ticket,token);
            else if (cmd.Action=="logout")
            {
                auth.Logout(token);
                http.Response.Headers[ClubSignIn.Header] = "clear";
            }
            return Results.Json(new { run, p.Revision, p.Choices, challenge, inbox, players,
                signedIn });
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
