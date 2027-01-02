using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

// A reference is not a command. Its key is scoped to the current D2 owner,
// site and journal. No booking, amount, coach, terms or author leaves this read.
internal sealed record CoachPayReceipt(Guid Key, string Operation, int Expected, bool Policy)
{
    internal static CoachPayReceipt Parse(CoachPayRequest cmd)
    {
        if (cmd.Actor != "owner" || cmd.Action != "lookup" || cmd.Run is not Guid run || run == Guid.Empty ||
            cmd.Key is not Guid key || key == Guid.Empty || cmd.Day != null || cmd.From != null ||
            cmd.CoachId != null || cmd.Terms != null || cmd.Before != null || cmd.Entry != null ||
            cmd.Version != null || cmd.Amount != null || cmd.Reason != null)
            throw new ClubFailure("invalid");
        return (cmd.Lookup, cmd.Revision, cmd.Sequence) switch
        {
            ("set" or "stop", >= 0 and < int.MaxValue, null) => new(key, cmd.Lookup, cmd.Revision.Value+1, true),
            ("record" or "record_no_show", null, 0) => new(key, cmd.Lookup, 1, false),
            ("correct" or "void", null, > 0 and < int.MaxValue) => new(key, cmd.Lookup, cmd.Sequence.Value+1, false),
            _ => throw new ClubFailure("invalid")
        };
    }

    internal int Verify(int version, string evidence)
    {
        var action = (Policy, version, evidence) switch
        {
            (true, > 0, "set" or "stop") => evidence,
            (false, 1, "lesson" or "cancelled") => "record",
            (false, 1, "no_show") => "record_no_show",
            (false, > 1, "rate_error" or "attendance_error") => "correct",
            (false, > 1, "void") => "void",
            _ => throw new ClubFailure("inconsistent")
        };
        if (action != Operation || version != Expected) throw new ClubFailure("invalid");
        return version;
    }
}

internal sealed partial class ClubStore
{
    private static async Task<int?> FindCoachOperation(NpgsqlConnection c, ClubSite site, CoachPayReceipt reference,
        CancellationToken ct)
    {
        // Both existing unique indexes start with (tenant, venue, staff_id, request_id).
        const string rule = """
            SELECT revision, CASE WHEN terms IS NULL THEN 'stop' ELSE 'set' END
            FROM club.coach_policy
            WHERE tenant=$1 AND venue=$2 AND staff_id=club.staff_id() AND request_id=$3
            """;
        const string posting = """
            SELECT sequence, reason FROM club.coach_accrual
            WHERE tenant=$1 AND venue=$2 AND staff_id=club.staff_id() AND request_id=$3
            """;
        await using var q = Query(c, reference.Policy ? rule : posting, site.Tenant, site.Venue, reference.Key);
        await using var row = await q.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return reference.Verify(row.GetInt32(0), row.GetString(1));
    }
}
