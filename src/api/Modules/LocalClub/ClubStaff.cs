using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StaffRequest(string Action, string? Code, int? Person, string? Role, int? Revision, bool? Enabled, int[]? Hours, string? Assignment);

internal sealed class ClubStaff
{
    internal const string Header = "X-Club-Staff";
    internal const string Page = "X-Club-View";
    internal bool Linked { get; } = Environment.GetEnvironmentVariable("CLUB_FORMAT") == "local-club/3";
    private readonly Queue<long> attempts = new();
    internal bool Enabled { get; } = Environment.GetEnvironmentVariable("CLUB_MODE") switch
    {
        "demo" => false, "staff" => true,
        _ => throw new InvalidOperationException("Run the private staff launcher.")
    };

    internal static Guid Token(HttpContext http, string header) =>
        Guid.TryParseExact(http.Request.Headers[header].ToString(), "N", out var value) ? value : Guid.Empty;

    internal string Verify(string? code)
    {
        // One private, loopback-only process. Bound work before examining any credential.
        lock (attempts)
        {
            long now = Environment.TickCount64;
            while (attempts.TryPeek(out long at) && now-at >= 60000) attempts.Dequeue();
            if (attempts.Count >= 30) throw new ClubFailure("limit");
            attempts.Enqueue(now);
        }
        if (code is not { Length: 24 } || !code.All(char.IsAsciiHexDigit)) throw new ClubFailure("denied");
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(code.ToLowerInvariant()));
        return Convert.ToHexString(hash);
    }
}

internal sealed partial class ClubStore
{
    private sealed record VenueAccess(BookingSelection Scope, Guid Session, PostgresVenueAuthority.VenueStamp Stamp, bool Staff);

    private static async Task<VenueAccess?> BindWeb(NpgsqlTransaction tx, string actor, HttpContext http, CancellationToken ct)
    {
        await Bind(tx.Connection!,actor,ct);
        if (actor is "visitor" or "player" or "guest" || !http.RequestServices.GetRequiredService<ClubStaff>().Enabled)
            return null;
        return await Admit(tx,ClubStaff.Token(http,ClubStaff.Header),ClubStaff.Token(http,ClubStaff.Page),ct);
    }

    private static async Task<VenueAccess> Admit(NpgsqlTransaction tx, Guid session, Guid view, CancellationToken ct)
    {
        if (session == Guid.Empty || view == Guid.Empty) throw new ClubFailure("denied");
        var c = tx.Connection!;
        await using (var bind = Query(c,"SELECT set_config('club.tariff_session',$1,true)",session.ToString("D")))
            await bind.ExecuteNonQueryAsync(ct);
        await using (var q = Query(c,"SELECT club.admit_staff($1)",view))
            if (await q.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("denied");

        return await ObserveBinding(tx,true,ct);
    }

    private static async Task<VenueAccess> AdmitClient(NpgsqlTransaction tx, Guid device, CancellationToken ct)
    {
        await using var q = Query(tx.Connection!,"SELECT set_config('club.client_device',$1,true)",device.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
        return await ObserveBinding(tx,false,ct);
    }

    private static async Task<VenueAccess> ObserveBinding(NpgsqlTransaction tx, bool staff, CancellationToken ct)
    {
        var c = tx.Connection!;
        // No tenant, subject, durable session or permission ID comes from the browser.
        StandAccountScope account;
        Guid venue, device, admission;
        await using (var q = Query(c,"SELECT tenant_id,account_id,venue_id,session_id,admission_id FROM club.d2_binding()"))
        await using (var row = await q.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) throw new ClubFailure("denied");
            account = new(row.GetGuid(0),row.GetGuid(1));
            venue = row.GetGuid(2);
            device = row.GetGuid(3);
            admission = row.GetGuid(4);
            if (await row.ReadAsync(ct)) throw new ClubFailure("denied");
        }
        if (!account.Valid || !await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,account,VenueSessionAuthority.Durable,ct))
            throw new ClubFailure("denied");
        var scope = new BookingSelection(new(account.TenantId,RoleScopeKind.Venue,venue),account.AccountId);
        var stamp = await PostgresVenueAuthority.ObserveVenueAsync(tx,scope,device,ct);
        if (stamp is null || stamp.Admission != admission) throw new ClubFailure("denied");
        return new(scope,device,stamp,staff);
    }

    private static async Task CommitWeb(NpgsqlTransaction tx, VenueAccess? access, CancellationToken ct, bool edit=false)
    {
        if (access is not null)
        {
            if (access.Staff) await RequireStaff(tx.Connection!,edit,ct);
            if (await PostgresVenueAuthority.ObserveVenueAsync(tx,access.Scope,access.Session,ct) != access.Stamp)
                throw new ClubFailure("denied");
        }
        await tx.CommitAsync(ct);
    }

    private static async Task<(string Actor,int Id)> ChooseAssignment(NpgsqlTransaction tx, string digest,
        string? selected, bool switching, Guid session, Guid view, CancellationToken ct)
    {
        var c = tx.Connection!;
        await using (var bind = Query(c,"SELECT set_config('club.login_digest',$1,true)",digest))
            await bind.ExecuteNonQueryAsync(ct);
        // RLS restricts both v2 (single) and v3 (linked) rows to the verified credential.
        var matches = new Dictionary<string,int>(StringComparer.Ordinal);
        await using (var accounts = Query(c,"SELECT actor,staff_id FROM club.staff_account WHERE tenant=1 AND venue=1"))
        await using (var rows = await accounts.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                matches.Add(rows.GetString(0),rows.GetInt32(1));
        if (matches.Count == 0) throw new ClubFailure("denied");
        if (selected is null)
        {
            if (matches.Count != 1) return (string.Empty,0);
            selected = matches.Keys.Single();
        }
        if (!matches.TryGetValue(selected,out int target)) throw new ClubFailure("denied");
        if (switching)
        {
            // Serialize simultaneous switches before observing the old admission.
            string source;
            await using (var device = Query(c,"""
                SELECT actor,staff_id FROM club.tariff_session
                WHERE session_id=$1 AND view_id=$2 AND revoked_at IS NULL FOR UPDATE
                """,session,view))
            await using (var row = await device.ExecuteReaderAsync(ct))
            {
                if (!await row.ReadAsync(ct)) throw new ClubFailure("denied");
                source = row.GetString(0);
                if (source == selected || !matches.TryGetValue(source,out int original) || original != row.GetInt32(1))
                    throw new ClubFailure("denied");
            }
            await Bind(c,source,ct);
            await Admit(tx,session,view,ct);
        }
        if (session != Guid.Empty)
        {
            // Failure to establish the target rolls this close (including D2) back.
            await using var revoke = Query(c,"""
                UPDATE club.tariff_session SET revoked_at=clock_timestamp()
                WHERE session_id=$1 AND revoked_at IS NULL
                """,session);
            if (await revoke.ExecuteNonQueryAsync(ct)!=1 && switching) throw new ClubFailure("denied");
        }
        return (selected,target);
    }

    internal async Task<IResult> Staff(HttpContext http, ClubStaff staff, NpgsqlDataSource issuer, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<StaffRequest>(ct);
            if (cmd is null) throw new ClubFailure("invalid");
            bool signIn = cmd.Action is "login" or "switch";
            if (!signIn && (cmd.Code is not null || cmd.Assignment is not null) ||
                cmd.Action == "switch" && cmd.Assignment is null ||
                cmd.Assignment is not (null or "coach" or "finance" or "owner" or "admin") ||
                cmd.Hours is not null && cmd.Action != "hours")
                throw new ClubFailure("invalid");
            if (cmd.Action is "team" or "access" or "hours") return await Team(http,cmd,ct);
            if (cmd is { Person:not null } or { Role:not null } or { Revision:not null } or { Enabled:not null } ||
                !signIn && cmd.Action is not ("current" or "logout"))
                throw new ClubFailure("invalid");
            Guid session = ClubStaff.Token(http,ClubStaff.Header);
            Guid view = ClubStaff.Token(http,ClubStaff.Page);
            var identity = signIn ? staff.Verify(cmd.Code) : null;
            await using var c = await issuer.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await using (var scope = Query(c,"""
                SELECT set_config('club.tenant','1',true),set_config('club.venue','1',true),
                    set_config('club.tariff_session',$1,true),set_config('lock_timeout','2500ms',true)
                """,session.ToString("D")))
                await scope.ExecuteNonQueryAsync(ct);

            if (cmd.Action == "logout")
            {
                await using var logout = Query(c,"""
                    UPDATE club.tariff_session SET revoked_at=clock_timestamp()
                    WHERE session_id=$1 AND view_id=$2 AND revoked_at IS NULL
                    """,session,view);
                if (await logout.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("denied");
                await tx.CommitAsync(ct);
                http.Response.Headers[ClubStaff.Header] = "clear";
                return Results.Json(new { signedIn=false });
            }

            string actor;
            if (identity is not null)
            {
                int staffId;
                (actor,staffId) = await ChooseAssignment(tx,identity,cmd.Assignment,cmd.Action=="switch",session,view,ct);
                if (staffId == 0)
                {
                    await using var options = Query(c,"SELECT club.login_roles()");
                    if (await options.ExecuteScalarAsync(ct) is not string[] { Length: > 0 } choices)
                        throw new ClubFailure("denied");
                    // No handle, view, staff data or mutation before a deliberate choice.
                    return Results.Json(new { signedIn=false, roles=choices });
                }
                await Bind(c,actor,ct);
                session = new Guid(RandomNumberGenerator.GetBytes(16));
                view = Guid.NewGuid();
                await using var issue = Query(c,"""
                    INSERT INTO club.tariff_session(session_id,tenant,venue,actor,staff_id,view_id,expires_at,may_edit)
                    SELECT $1,tenant,venue,actor,staff_id,$2,clock_timestamp()+interval '30 minutes',actor IN ('owner','admin')
                    FROM club.staff_assignment WHERE tenant=1 AND venue=1 AND actor=$3 AND staff_id=$4 AND enabled
                    FOR SHARE
                    """,session,view,actor,staffId);
                if (await issue.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("denied");
            }
            else
            {
                if (session == Guid.Empty) throw new ClubFailure("denied");
                await using (var q = Query(c,"SELECT actor,view_id FROM club.tariff_session WHERE session_id=$1",session))
                await using (var r = await q.ExecuteReaderAsync(ct))
                {
                    if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
                    actor = r.GetString(0);
                    view = r.GetGuid(1);
                }
                await Bind(c,actor,ct);
            }
            var admission = await Admit(tx,session,view,ct);
            await using var person = Query(c,"SELECT current_setting('club.author')");
            var name = (string)(await person.ExecuteScalarAsync(ct))!;
            string[]? roles = null;
            if (staff.Linked)
            {
                await using var choices = Query(c,"SELECT club.staff_roles()");
                roles = await choices.ExecuteScalarAsync(ct) as string[];
                if (roles is null || !roles.Contains(actor)) throw new ClubFailure("denied");
            }
            await CommitWeb(tx,admission,ct);
            if (identity is not null) http.Response.Headers[ClubStaff.Header] = session.ToString("N");
            if (roles is { Length: > 1 })
                return Results.Json(new { signedIn=true, name, actor, view=view.ToString("N"), roles });
            return Results.Json(new { signedIn=true, name, actor, view=view.ToString("N") });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            int status = e.Code switch { "limit"=>429, "denied"=>403, "stale" or "scheduled"=>409, _=>400 };
            return Results.Json(new { error=e.Code },statusCode:status);
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }

    private async Task<IResult> Team(HttpContext http, StaffRequest cmd, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var admission = await BindWeb(tx,"owner",http,ct);
        if (cmd.Action=="hours")
        {
            if (cmd.Person is not > 0 || cmd.Revision is not > 0 || cmd.Role!="coach" || cmd.Enabled is not null
                || cmd.Hours is not { Length:14 }) throw new ClubFailure("invalid");
            await using var shift = Query(c,"""
                SELECT club.valid_hours($3) FROM club.coach_calendar c
                JOIN club.staff_assignment a USING(tenant,venue,actor,staff_id)
                WHERE c.tenant=1 AND c.venue=1 AND c.staff_id=$1 AND c.revision=$2 AND a.enabled
                FOR UPDATE OF c FOR SHARE OF a
                """,cmd.Person.Value,cmd.Revision.Value,cmd.Hours);
            if (await shift.ExecuteScalarAsync(ct) is not bool valid) throw new ClubFailure("stale");
            if (!valid) throw new ClubFailure("invalid");
            await using var conflicts = Query(c,"SELECT club.shift_conflict($1,$2)",cmd.Person.Value,cmd.Hours);
            if (await conflicts.ExecuteScalarAsync(ct) is true) throw new ClubFailure("scheduled");
            await using var save = Query(c,"""
                UPDATE club.coach_calendar SET hours=$2
                WHERE tenant=1 AND venue=1 AND staff_id=$1 AND hours<>$2
                """,cmd.Person.Value,cmd.Hours);
            await save.ExecuteNonQueryAsync(ct);
        }
        if (cmd.Action=="access")
        {
            if (cmd.Person is not > 0 || cmd.Revision is not > 0 || cmd.Enabled is null ||
                cmd.Role is not ("owner" or "admin" or "finance" or "coach")) throw new ClubFailure("invalid");
            await using var change = Query(c,"""
                UPDATE club.staff_assignment SET enabled=$1
                WHERE tenant=1 AND venue=1 AND actor=$2 AND staff_id=$3 AND revision=$4
                    AND staff_id<>club.staff_id() AND enabled<>$1
                """,cmd.Enabled.Value,cmd.Role,cmd.Person.Value,cmd.Revision.Value);
            if (await change.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("stale");
        }
        var members = new List<object>();
        await using (var q = Query(c,"""
            SELECT staff_id,display_name,actor,enabled,a.revision,staff_id=club.staff_id(),c.hours,c.revision
            FROM club.staff_assignment a LEFT JOIN club.coach_calendar c USING(tenant,venue,actor,staff_id)
            WHERE tenant=1 AND venue=1 ORDER BY staff_id,actor
            """))
        await using (var r = await q.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                members.Add(new { person=r.GetInt32(0), name=r.GetString(1), role=r.GetString(2),
                    enabled=r.GetBoolean(3), revision=r.GetInt32(4), self=r.GetBoolean(5),
                    hours=r.IsDBNull(6) ? null : r.GetFieldValue<int[]>(6),
                    scheduleVersion=r.IsDBNull(7) ? (int?)null : r.GetInt32(7) });
        await CommitWeb(tx,admission,ct);
        return Results.Json(new { members });
    }
}
