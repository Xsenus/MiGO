using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DirectoryRequest(string Actor, string Action, Guid? Run, string? Subject,
    int? Revision, string? Reason, Guid? Key);

internal sealed partial class ClubStore
{
    private static async Task<string[]> Profiles(NpgsqlConnection c, CancellationToken ct)
    {
        await using var q = Query(c, "SELECT ARRAY(SELECT club.available_profiles(1,1))");
        return (string[])(await q.ExecuteScalarAsync(ct))!;
    }

    private static async Task RequireActive(NpgsqlConnection c, string subject, CancellationToken ct)
    {
        await using var q = Query(c, "SELECT club.admit_profile(1,1,$1)", subject);
        if (await q.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
    }

    internal async Task<IResult> People(HttpContext http, ClubSignIn auth, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<DirectoryRequest>(ct);
            if (cmd?.Actor is not ("owner" or "admin")) throw new ClubFailure("denied");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var admission = await BindWeb(tx, cmd.Actor, http, ct);
            // The old single-profile directory is only for players in personal sign-in mode.
            // Employee access must be changed on the specific assignment, never on a role.
            bool personal = http.RequestServices.GetRequiredService<ClubStaff>().Enabled;
            if (personal && cmd.Action != "read" && cmd.Subject is not ("player" or "guest"))
                throw new ClubFailure("denied");
            string result = "read";
            if (cmd.Action != "read")
            {
                if (cmd.Run != run) throw new ClubFailure("reset");
                if (cmd.Action is not ("archive" or "restore") || cmd.Subject is not { Length: > 0 } ||
                    cmd.Revision is not > 0 || cmd.Reason == null || cmd.Key is not Guid key)
                    throw new ClubFailure("invalid");
                await using var change = Query(c, "SELECT club.change_card(1,1,$1,$2,$3,$4,$5)",
                    cmd.Subject, cmd.Revision.Value, cmd.Action == "archive", cmd.Reason, key);
                result = await change.ExecuteScalarAsync(ct) as string ?? throw new ClubFailure("invalid");
                if (result is not ("applied" or "duplicate")) throw new ClubFailure(result);
            }
            var cards = new List<object>();
            await using (var q = Query(c, "SELECT * FROM club.directory_items(1,1)"))
            await using (var r = await q.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    if (personal && r.GetString(0) is not ("player" or "guest")) continue;
                    cards.Add(new
                    {
                        subject = r.GetString(0), archived = r.GetBoolean(1), revision = r.GetInt32(2),
                        canManage = r.GetBoolean(3), blocker = r.IsDBNull(4) ? null : r.GetString(4),
                        events = JsonSerializer.Deserialize<JsonElement>(r.GetString(5)),
                        visits = JsonSerializer.Deserialize<JsonElement>(r.GetString(6))
                    });
                }
            }
            // The profile lock still excludes both new challenges and verification.
            // Replaying an old command must never invalidate a newer session.
            if (result == "applied") auth.Revoke(cmd.Subject!);
            await CommitWeb(tx,admission,ct);
            return Results.Json(new { run, result, cards });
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
