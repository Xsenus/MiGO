using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ReissueRequest(string Action,string Role,int Person,int Revision,
        Guid? Version,bool? Verified,string? Code)
    {
        public override string ToString() => nameof(ReissueRequest);
        internal bool Valid => Role is "owner" or "admin" or "finance" or "coach" &&
            Person>0 && Revision>0 && Action switch
            {
                "preview" => Version is null && Verified is null && Code is null,
                "issue" => Version is { } v && v!=Guid.Empty && Verified==true && Code is not null,
                _ => false
            };
    }

    private sealed record ReissueMember(StaffSubject Subject,string Name,bool Enabled,int Revision,Guid Stamp);

    private static async Task<ReissueMember[]> NativeMembers(NpgsqlConnection c,string role,int person,CancellationToken ct)
    {
        await using var q = Query(c,"SELECT * FROM club.reissue_roles($1,$2)",role,person);
        await using var r = await q.ExecuteReaderAsync(ct);
        var rows = new List<ReissueMember>();
        while (await r.ReadAsync(ct))
            rows.Add(new(new(r.GetString(0),r.GetInt32(1),r.GetGuid(2)),r.GetString(3),
                r.GetBoolean(4),r.GetInt32(5),r.GetGuid(6)));
        if (rows.Count is <1 or >4) throw new ClubFailure("stale");
        return rows.ToArray();
    }

    private static async Task<ReissueMember[]> Affected(NpgsqlConnection c,ClubStaff staff,
        VenueAccess access,ReissueRequest cmd,CancellationToken ct)
    {
        var native = await NativeMembers(c,cmd.Role,cmd.Person,ct);
        var chosen = native.SingleOrDefault(r=>r.Subject.Actor==cmd.Role && r.Subject.Person==cmd.Person);
        if (chosen is null || !chosen.Enabled || chosen.Revision!=cmd.Revision) throw new ClubFailure("stale");
        var group = staff.Links.Find(chosen.Subject.Account);
        var result = new List<ReissueMember>();
        if (group is null) result.AddRange(native);
        else
        {
            // A linked person's active code belongs to the first original identity,
            // even when the owner chose a row associated with a retired code.
            if (group.Tenant!=access.Scope.Scope.TenantId || group.Venue!=access.Scope.Scope.VenueId)
                throw new ClubFailure("stale");
            foreach (var credential in group.Credentials)
            {
                var set = credential.Contains(chosen.Subject) ? native :
                    await NativeMembers(c,credential[0].Actor,credential[0].Person,ct);
                if (!set.Select(r=>r.Subject).SequenceEqual(credential)) throw new ClubFailure("stale");
                result.AddRange(set);
            }
        }
        if (result.Any(r=>r.Subject.Actor=="owner" || r.Subject.Account==access.Scope.SubjectId))
            throw new ClubFailure("stale");
        return result.ToArray();
    }

    private static async Task LockIssuance(NpgsqlConnection c,bool exclusive,CancellationToken ct)
    {
        // Acquire before reading a digest or a device. A login that observed
        // the prior credential must commit before revocation, or read the new one.
        const string key = "hashtextextended('club:staff-issuance:1:1',0)";
        await using var gate = Query(c,exclusive ? "SELECT pg_advisory_xact_lock("+key+")" :
            "SELECT pg_advisory_xact_lock_shared("+key+")");
        await gate.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<IResult> StaffReissue(HttpContext http,ClubStaff staff,
        NpgsqlDataSource issuer,CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<ReissueRequest>(ct);
            if (cmd is null || !cmd.Valid) throw new ClubFailure("invalid");
            await using var c = await issuer.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await Bind(c,"owner",ct);
            if (cmd.Action=="issue") await LockIssuance(c,true,ct);
            var access = await Admit(tx,ClubStaff.Token(http,ClubStaff.Header),ClubStaff.Token(http,ClubStaff.Page),ct);
            await RequireStaff(c,true,ct);
            await using var supported = Query(c,"SELECT to_regprocedure('club.reissue_roles(text,integer)') IS NOT NULL");
            if (await supported.ExecuteScalarAsync(ct) is not true) return Results.NotFound();
            if (cmd.Action=="issue") await VerifyPersonalCode(c,staff,access,"owner",cmd.Code,ct);
            var rows = await Affected(c,staff,access,cmd,ct);
            // Bind review to all assignments and the primary credential, without
            // exposing any account UUID or the database version of a credential.
            var stamp = JsonSerializer.SerializeToUtf8Bytes(rows.Select(r=>new {r.Subject,r.Revision,r.Stamp}));
            var version = new Guid(SHA256.HashData(stamp).AsSpan(0,16));
            if (cmd.Action=="preview")
            {
                var members = rows.Select(r=>new {
                    role=r.Subject.Actor,person=r.Subject.Person,name=r.Name,enabled=r.Enabled
                }).ToArray();
                await CommitWeb(tx,access,ct,true);
                return Results.Json(new { members,version });
            }
            if (cmd.Version!=version) throw new ClubFailure("stale");
            var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var digest = SHA256.HashData(Encoding.ASCII.GetBytes(code));
            await using var issue = Query(c,"SELECT club.reissue_code($1,$2,$3,$4)",
                rows[0].Subject.Account,rows[0].Stamp,rows.Select(r=>r.Subject.Account).ToArray(),digest);
            if (await issue.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
            await CommitWeb(tx,access,ct,true);
            return Results.Json(new { code });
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
