using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

// A credential set is the exact native v2 account or the v3 group issued together.
// No names, codes, digests, sessions or rights are stored in the link.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StaffSubject(string Actor, int Person, Guid Account);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StaffLink(Guid Tenant, Guid Venue, Guid ApprovedBy, StaffSubject[][] Credentials)
{
    internal IEnumerable<StaffSubject> Subjects => Credentials.SelectMany(group => group);

    internal void Match(BookingSelection actual, string actor)
    {
        if (actual.Scope.TenantId != Tenant || actual.Scope.VenueId != Venue ||
            !Subjects.Any(m => m.Actor == actor && m.Account == actual.SubjectId))
            throw new ClubFailure("denied");
    }
}

// Immutable during service. Only the offline, locked launcher can publish a new roster.
internal sealed class StaffLinks
{
    private readonly Dictionary<Guid,StaffLink> bySubject = new();
    internal StaffLink[] Groups { get; }

    internal StaffLinks(string? json)
    {
        Groups = json is null ? [] : JsonSerializer.Deserialize<StaffLink[]>(json) ?? throw new JsonException();
        foreach (var group in Groups)
        {
            if (group is not { Credentials.Length: >= 2 and <= 4 } ||
                group.Tenant == Guid.Empty || group.Venue == Guid.Empty || group.ApprovedBy == Guid.Empty ||
                group.Credentials.Any(set => set is not { Length: >= 1 and <= 4 }) ||
                group.Tenant != Groups[0].Tenant || group.Venue != Groups[0].Venue)
                throw new JsonException();
            var roles = new HashSet<string>();
            foreach (var s in group.Subjects)
            {
                if (s is not { Person: > 0, Actor: "owner" or "admin" or "finance" or "coach" } ||
                    s.Account == Guid.Empty || !roles.Add(s.Actor) || !bySubject.TryAdd(s.Account,group) ||
                    s.Actor == "owner" && !group.Credentials[0].Contains(s))
                    throw new JsonException();
            }
        }
    }

    internal StaffLink? Find(Guid account) => bySubject.GetValueOrDefault(account);

    internal StaffLink? Primary(StaffSubject[] direct)
    {
        if (direct.Length == 0) throw new ClubFailure("denied");
        var group = direct.Select(s => Find(s.Account)).FirstOrDefault(g => g is not null);
        // Reject the secondary code even when used for its former native role.
        if (group is not null && !group.Credentials[0].SequenceEqual(direct))
            throw new ClubFailure("denied");
        return group;
    }
}

internal sealed partial class ClubStore
{
    private static async Task<StaffSubject[]> Credential(NpgsqlConnection c, string digest, CancellationToken ct)
    {
        await using var bind = Query(c,"SELECT set_config('club.login_digest',$1,true)",digest);
        await bind.ExecuteNonQueryAsync(ct);
        // RLS matches only the supplied credential, including currently paused assignments.
        await using var accounts = Query(c,"""
            SELECT actor,staff_id,account_id FROM club.staff_account
            WHERE tenant=1 AND venue=1 ORDER BY actor COLLATE "C"
            """);
        var result = new List<StaffSubject>();
        await using var rows = await accounts.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            result.Add(new(rows.GetString(0),rows.GetInt32(1),rows.GetGuid(2)));
        if (result.Count == 0) throw new ClubFailure("denied");
        return result.ToArray();
    }

    private static async Task<(Guid Session,Guid View)> IssueStaff(NpgsqlConnection c, StaffSubject target, CancellationToken ct)
    {
        await Bind(c,target.Actor,ct);
        var session = new Guid(RandomNumberGenerator.GetBytes(16));
        var view = Guid.NewGuid();
        await using var issue = Query(c,"""
            INSERT INTO club.tariff_session(session_id,tenant,venue,actor,staff_id,view_id,expires_at,may_edit)
            SELECT $1,tenant,venue,actor,staff_id,$2,clock_timestamp()+interval '30 minutes',actor IN ('owner','admin')
            FROM club.staff_assignment WHERE tenant=1 AND venue=1 AND actor=$3 AND staff_id=$4 AND enabled
            FOR SHARE
            """,session,view,target.Actor,target.Person);
        if (await issue.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("denied");
        return (session,view);
    }

    // Labels only, no session. Use a savepoint so even a multi-role lookup leaves
    // the caller's original actor, D2 context and stamp intact before CommitWeb.
    private static async Task<string[]> LinkedRoles(NpgsqlTransaction tx, StaffLink group, CancellationToken ct)
    {
        var c = tx.Connection!;
        var visible = new List<string>();
        await tx.SaveAsync("role_list",ct);
        foreach (var member in group.Subjects.OrderBy(s => s.Actor,StringComparer.Ordinal))
        {
            if (!await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,new(group.Tenant,member.Account),
                    VenueSessionAuthority.Durable,ct)) throw new ClubFailure("denied");
            await using var bind = Query(c,"SELECT set_config('club.actor',$1,true)",member.Actor);
            await bind.ExecuteNonQueryAsync(ct);
            await using var available = Query(c,"""
                SELECT club.authorize() AND EXISTS (
                    SELECT FROM club.staff_assignment
                    WHERE tenant=1 AND venue=1 AND actor=$1 AND staff_id=$2 AND enabled
                ) AND EXISTS (
                    SELECT FROM migo_c1_read.tenant_state t
                    JOIN migo_session_store.membership_admission m USING(tenant_id)
                    JOIN migo_d2_scope.venue_admission a USING(tenant_id,account_id,admission_id)
                    JOIN migo_c1_read.venue_grant g USING(tenant_id,account_id,venue_id)
                    WHERE t.tenant_id=$3 AND m.account_id=$4 AND a.venue_id=$5
                      AND t.enabled AND g.active AND m.admitted_at <= statement_timestamp() AND m.revoked_at IS NULL
                )
                """,member.Actor,member.Person,group.Tenant,member.Account,group.Venue);
            if (await available.ExecuteScalarAsync(ct) is true) visible.Add(member.Actor);
        }
        await tx.RollbackAsync("role_list",ct);
        await tx.ReleaseAsync("role_list",ct);
        if (visible.Count == 0) throw new ClubFailure("denied");
        return visible.ToArray();
    }
}
