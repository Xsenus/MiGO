using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record DevicesRequest(string Actor, string Action, Guid? Before, Guid? Device, string? Code)
    {
        public override string ToString() => nameof(DevicesRequest);
        internal bool Valid => Actor is "owner" or "admin" or "finance" or "coach" &&
            Before!=Guid.Empty && Device!=Guid.Empty && Action switch
            {
                "list" => Device is null && Code is null,
                "check" => Before is null && Device.HasValue && Code is null,
                "end" => Before is null && Device.HasValue && Code is not null,
                _ => false
            };
    }

    private sealed record ActiveDevice(Guid Reference,DateTimeOffset Started,DateTimeOffset Expires,string Method);

    private static async Task VerifyPersonalCode(NpgsqlConnection c, ClubStaff staff, VenueAccess access,
        string actor, string? code, CancellationToken ct)
    {
        try
        {
            var direct = await Credential(c,staff.Verify(code),ct);
            if (staff.Links.Primary(direct) is { } group) group.Match(access.Scope,actor);
            else if (!direct.Any(s => s.Actor==actor && s.Account==access.Scope.SubjectId))
                throw new ClubFailure("denied");
        }
        catch (ClubFailure e) when (e.Code=="denied") { throw new ClubFailure("wrong"); }
    }

    internal static async Task<IResult> StaffDevices(HttpContext http,ClubStaff staff,
        NpgsqlDataSource issuer,CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<DevicesRequest>(ct);
            if (cmd is null || !cmd.Valid) throw new ClubFailure("invalid");
            await using var c = await issuer.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await Bind(c,cmd.Actor,ct);
            if (cmd.Action=="end")
            {
                // Both devices might attempt to close each other. Acquire this
                // local site lock before either device takes its own row lock.
                await using var gate = Query(c,"SELECT pg_advisory_xact_lock(hashtextextended('club:device-end:1:1',0))");
                await gate.ExecuteNonQueryAsync(ct);
            }
            var access = await Admit(tx,ClubStaff.Token(http,ClubStaff.Header),ClubStaff.Token(http,ClubStaff.Page),ct);
            await using var supported = Query(c,"SELECT to_regprocedure('club.personal_devices(uuid,uuid)') IS NOT NULL");
            if (await supported.ExecuteScalarAsync(ct) is not true) return Results.NotFound();
            if (cmd.Action=="end")
            {
                await VerifyPersonalCode(c,staff,access,cmd.Actor,cmd.Code,ct);
                await using var close = Query(c,"SELECT club.end_other_device($1)",cmd.Device!.Value);
                if (await close.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
                await CommitWeb(tx,access,ct);
                return Results.Json(new { ended=true });
            }
            var rows = new List<ActiveDevice>();
            await using (var read = Query(c,"SELECT * FROM club.personal_devices(NULLIF($1,$3),NULLIF($2,$3))",
                cmd.Before ?? Guid.Empty,cmd.Device ?? Guid.Empty,Guid.Empty))
            await using (var row = await read.ExecuteReaderAsync(ct))
            {
                while (await row.ReadAsync(ct))
                {
                    if (row.GetBoolean(1)!=(rows.Count==0)) throw new ClubFailure("denied");
                    rows.Add(new(row.GetGuid(0),new(row.GetDateTime(2)),new(row.GetDateTime(3)),
                        row.IsDBNull(4) ? "unknown" : row.GetString(4)));
                }
            }
            if (rows.Count==0) throw new ClubFailure("denied");
            await CommitWeb(tx,access,ct);
            if (cmd.Action=="check") return Results.Json(new { active=rows.Skip(1).Any(d=>d.Reference==cmd.Device) });
            return Results.Json(new { current=rows[0], others=rows.Skip(1).Take(8).ToArray(), more=rows.Count>9 });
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
