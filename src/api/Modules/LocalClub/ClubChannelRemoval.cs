using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    private sealed record ChannelRule(int Revision, bool Allowed);

    private static async Task<ChannelRule> ChannelPolicy(NpgsqlConnection c, VenueAccess access,
        MessengerRequest cmd, CancellationToken ct)
    {
        bool edit = cmd.Action=="policy";
        if (edit && cmd.Actor!="owner") throw new ClubFailure("denied");
        var tenant = access.Scope.Scope.TenantId;
        var guard = edit ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
        await using (var gate = Query(c,$"SELECT {guard}(hashtextextended($1,0))","club:channel-policy:"+tenant.ToString("D")))
            await gate.ExecuteNonQueryAsync(ct);
        ChannelRule rule;
        await using (var read = Query(c,"""
            SELECT revision,allowed FROM club.channel_policy WHERE tenant_id=$1 ORDER BY revision DESC LIMIT 1
            """,tenant))
        await using (var row = await read.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) throw new ClubFailure("denied");
            rule = new(row.GetInt32(0),row.GetBoolean(1));
        }
        if (cmd.Revision is { } revision && revision!=rule.Revision) throw new ClubFailure("stale");
        if (!edit || cmd.Allowed==rule.Allowed) return rule;
        var next = new ChannelRule(checked(rule.Revision+1),cmd.Allowed!.Value);
        await using var q = Query(c,"""
            INSERT INTO club.channel_policy(tenant_id,revision,allowed,session_id,account_id)
            VALUES($1,$2,$3,$4,$5)
            """,tenant,next.Revision,next.Allowed,access.Session,access.Scope.SubjectId);
        if (await q.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("stale");
        return next;
    }

    private static async Task Disconnect(NpgsqlConnection c, ClubStaff staff, VenueAccess access,
        MessengerRequest cmd, ChannelRule rule, CancellationToken ct)
    {
        if (!rule.Allowed) throw new ClubFailure("stale");
        try
        {
            // Reuse the normal throttle and the primary-only credential lookup.
            // No new login or change of device, role or membership is performed.
            var direct = await Credential(c,staff.Verify(cmd.Code),ct);
            if (staff.Links.Primary(direct) is { } group) group.Match(access.Scope,cmd.Actor);
            else if (!direct.Any(s => s.Actor==cmd.Actor && s.Account==access.Scope.SubjectId))
                throw new ClubFailure("denied");
        }
        catch (ClubFailure e) when (e.Code=="denied") { throw new ClubFailure("wrong"); }

        await using var q = Query(c,"SELECT club.remove_channel($1,$2,$3)",
            cmd.Provider!,cmd.Version!.Value,rule.Revision);
        if (await q.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
    }
}
