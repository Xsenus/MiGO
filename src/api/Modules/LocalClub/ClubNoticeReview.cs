using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record NoticeReviewRequest(string Actor, string Action, Guid? Run, int? Revision, bool? Admin,
    string? Handle, string? Before, string? Filter = null)
{
    internal void Validate()
    {
        static bool Key(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
        if (Actor is not ("owner" or "admin") || (Action == "save" && Actor != "owner"))
            throw new ClubFailure("denied");
        if (Action is not ("options" or "save" or "list" or "inspect" or "retry") ||
            (Action == "options" ? Run != null || Revision != null : Run == null || Revision is not >= 0) ||
            (Action == "save") != (Admin != null) ||
            (Before != null && (Action != "list" || !Key(Before))) ||
            (Filter != null && (Action != "list" || Filter is not ("missing" or "different" or "repeated"))) ||
            (Action is "inspect" or "retry" ? !Key(Handle) : Handle != null))
            throw new ClubFailure("invalid");
    }
}

internal sealed partial class ClubStore
{
    private sealed record NoticePermission(int Revision, bool Admin, bool Permitted);
    private sealed record NoticeCase(string Handle, string Recipient, string Kind, DateTimeOffset Starts,
        int Court, DateTimeOffset Created, DateTimeOffset? Expires, string Status, string? ByRole,
        bool Own, DateTimeOffset? RepeatedAt);

    internal async Task<IResult> ReviewNotice(HttpContext http, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<NoticeReviewRequest>(ct) ?? throw new ClubFailure("invalid");
            cmd.Validate();
            var site = ClubSite.Home;
            var save = cmd.Action == "save";
            var edit = save || (cmd.Action == "retry" && cmd.Actor == "owner");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var access = await BindWeb(tx,cmd.Actor,http,ct) ?? throw new ClubFailure("denied");
            if (cmd.Action != "options" && cmd.Run != run) throw new ClubFailure("reset");
            await using (var probe = Query(c,"SELECT to_regclass('club.notice_repeat') IS NOT NULL"))
                if (await probe.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("upgrade_required");

            // Order a club-wide revocation with all reads and restores. Recheck D2 after waiting.
            var gate = save ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
            await using (var guard = Query(c,$"SELECT {gate}(hashtextextended('club:notice:'||$1::int,0))",site.Tenant))
                await guard.ExecuteNonQueryAsync(ct);
            await RequireWebAccess(tx,access,ct,edit);
            NoticePermission policy;
            await using (var q = Query(c,"SELECT * FROM club.notice_rights($1,$2)",site.Tenant,site.Venue))
            await using (var r = await q.ExecuteReaderAsync(ct))
            {
                if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
                policy = new(r.GetInt32(0),r.GetBoolean(1),r.GetBoolean(2));
            }
            if (!policy.Permitted && cmd.Action != "options") throw new ClubFailure("denied");
            if (cmd.Action != "options" && policy.Revision != cmd.Revision) throw new ClubFailure("stale");
            if (cmd.Filter != null)
            {
                await using var probe = Query(c,"SELECT to_regprocedure('club.notice_page(int,int,int,text,text)') IS NOT NULL");
                if (await probe.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("upgrade_required");
            }
            if (cmd.Action is "options" or "save")
            {
                if (save && policy.Admin != cmd.Admin)
                {
                    await using var q = Query(c,"SELECT club.notice_allow($1,$2,$3,$4)",
                        site.Tenant,site.Venue,policy.Revision,cmd.Admin!.Value);
                    if (await q.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
                    policy = new(checked(policy.Revision+1),cmd.Admin.Value,true);
                }
                await CommitWeb(tx,access,ct,edit);
                return Results.Json(new { run, policy.Revision, policy.Admin, policy.Permitted });
            }

            // Even after a lost response, return the actual state and author, not an inferred delivery result.
            if (cmd.Action == "retry")
            {
                await using var q = Query(c,"SELECT club.notice_retry($1,$2,$3,$4)",
                    site.Tenant,site.Venue,policy.Revision,cmd.Handle!);
                await q.ExecuteScalarAsync(ct);
            }
            var cases = new List<NoticeCase>(11);
            var statement = cmd.Filter == null
                ? "SELECT * FROM club.notice_cases($1,$2,$3,nullif($4,''),nullif($5,''))"
                : "SELECT * FROM club.notice_page($1,$2,$3,nullif($4,''),$5)";
            await using (var q = Query(c,statement,
                site.Tenant,site.Venue,policy.Revision,cmd.Before ?? "",cmd.Filter ?? cmd.Handle ?? ""))
            await using (var r = await q.ExecuteReaderAsync(ct))
            {
                DateTimeOffset Time(int i) => ClubRules.Local(new DateTimeOffset(r.GetDateTime(i)));
                while (await r.ReadAsync(ct))
                {
                    // A changed inbox row is a discrepancy even when a historical repeat exists.
                    var status = r.GetString(7);
                    var restored = status == "repeated";
                    cases.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),Time(3),r.GetInt32(4),Time(5),
                        r.IsDBNull(6) ? null : Time(6),status,restored ? r.GetString(8) : null,
                        restored && r.GetBoolean(9),restored ? Time(10) : null));
                }
            }
            if (cmd.Handle != null && (cases.Count != 1 || cases[0].Handle != cmd.Handle))
                throw new ClubFailure("changed");
            await CommitWeb(tx,access,ct,edit);
            var items = cases.Take(10);
            var more = cases.Count > 10;
            return cmd.Filter == null ? Results.Json(new { run, policy.Revision, items, more })
                : Results.Json(new { run, policy.Revision, cmd.Filter, items, more });
        }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error = e.Code }, statusCode: e.Code switch
            {
                "denied" => 403, "invalid" => 400, "stale" or "reset" or "changed" or "upgrade_required" => 409, _ => 503
            });
        }
        catch (PostgresException e) when (e.SqlState is "23505" or "40001" or "42501")
        {
            return Results.Json(new { error = "changed" }, statusCode: 409);
        }
        catch (NpgsqlException) { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
    }
}
