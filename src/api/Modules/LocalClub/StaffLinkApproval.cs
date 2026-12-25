using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

// Used only by the offline console with PostgreSQL held by the saved-club launcher.
// All trial logins use the normal issuer and D2. They are always rolled back.
internal sealed partial class ClubStore
{
    internal static async Task<(StaffLink[] Groups, string[] Summary)> ApproveLink(
        NpgsqlConnection c, ClubStaff staff, string[] codes, bool unlink, CancellationToken ct)
    {
        if (codes.Length != 3 || !staff.Enabled) throw new ClubFailure("denied");
        var hashes = codes.Select(staff.Verify).ToArray();
        if (hashes[1] == hashes[2]) throw new ClubFailure("denied");
        await using var tx = await c.BeginTransactionAsync(ct);
        await using var scope = Query(c,"""
            SELECT set_config('club.tenant','1',true),set_config('club.venue','1',true),
                set_config('lock_timeout','2500ms',true)
            """);
        await scope.ExecuteNonQueryAsync(ct);
        var ownerSet = await Credential(c,hashes[0],ct);
        var ownerGroup = staff.Links.Primary(ownerSet);
        var owner = ownerSet.SingleOrDefault(s => s.Actor == "owner") ?? throw new ClubFailure("denied");
        var primary = await Credential(c,hashes[1],ct);
        var additional = await Credential(c,hashes[2],ct);
        var existing = staff.Links.Primary(primary);
        var groups = staff.Links.Groups.ToList();
        if (existing is not null) groups.Remove(existing);
        var sets = existing?.Credentials.ToList() ?? [primary];
        // An existing owner code can remain primary, but can never be absorbed by another code.
        if (additional.Any(s => s.Actor == "owner")) throw new ClubFailure("denied");
        if (unlink)
        {
            if (existing is null || sets.RemoveAll(s => s.SequenceEqual(additional)) != 1)
                throw new ClubFailure("denied");
        }
        else
        {
            if (additional.Any(s => staff.Links.Find(s.Account) is not null) ||
                additional.Select(s => s.Actor).Intersect(sets.SelectMany(s => s).Select(s => s.Actor)).Any())
                throw new ClubFailure("denied");
            sets.Add(additional);
        }

        var summary = new List<string>();
        async Task<VenueAccess> Prove(StaffSubject member, string prefix)
        {
            var (session,view) = await IssueStaff(c,member,ct);
            var access = await Admit(tx,session,view,ct);
            if (access.Scope.SubjectId != member.Account) throw new ClubFailure("denied");
            await RequireStaff(c,member.Actor == "owner",ct);
            await using var label = Query(c,"SELECT current_setting('club.author')");
            summary.Add($"{prefix} · {member.Actor} · {await label.ExecuteScalarAsync(ct)}");
            return access;
        }

        var proof = await Prove(owner,"Подтверждает владелец");
        ownerGroup?.Match(proof.Scope,owner.Actor);
        var tenant = proof.Scope.Scope.TenantId;
        var venue = proof.Scope.Scope.VenueId ?? throw new ClubFailure("denied");
        if (existing is not null && (existing.Tenant != tenant || existing.Venue != venue))
            throw new ClubFailure("denied");
        // Show all roles affected, including already linked ones. Recheck each admission.
        foreach (var member in sets.SelectMany(set => set).Concat(unlink ? additional : []))
        {
            var label = primary.Contains(member) ? "Основной код" :
                additional.Contains(member) ? "Второй код" : "Уже связана";
            var access = await Prove(member,label);
            if (access.Scope.Scope != proof.Scope.Scope) throw new ClubFailure("denied");
        }
        if (sets.Count > 1) groups.Add(new(tenant,venue,owner.Account,sets.ToArray()));
        await tx.RollbackAsync(ct);
        return (groups.ToArray(),summary.ToArray());
    }
}
