using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    // Commands share the venue gate with policy changes. The first posting is possible
    // only for a terminal lesson. A later correction never evaluates today's policy.
    private static async Task<int> PostCoachPay(NpgsqlConnection c,ClubSite site,DateTimeOffset start,
        List<CoachPolicy> rules,CoachPayRequest cmd,int revision,CancellationToken ct)
    {
        if (cmd.Key is not Guid key || key==Guid.Empty || cmd.Entry is not Guid id || id==Guid.Empty ||
            cmd.Day is null || cmd.Before!=null || cmd.Version is not > 0 || cmd.Revision is not >= 0 ||
            cmd.Amount is not (>=0 and <=100_000_000) || cmd.Sequence is not >= 0)
            throw new ClubFailure("invalid");
        var correction = cmd.Action=="correct";
        if (correction ? cmd.Sequence==0 || cmd.Reason is not ("rate_error" or "attendance_error" or "void") ||
            cmd.Reason=="void" && cmd.Amount!=0 : cmd.Sequence!=0 || cmd.Reason!=null)
            throw new ClubFailure("invalid");
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd with { Run=null }));
        await using (var lookup = Query(c,"""
            SELECT sequence,fingerprint FROM club.coach_accrual
            WHERE tenant=$1 AND venue=$2 AND staff_id=club.staff_id() AND request_id=$3
            """,site.Tenant,site.Venue,key))
        await using (var r = await lookup.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct))
            {
                if (!r.GetFieldValue<byte[]>(1).SequenceEqual(fingerprint)) throw new ClubFailure("invalid");
                return r.GetInt32(0);
            }
        if (cmd.Revision!=revision) throw new ClubFailure("stale");
        // A pre-end attendance may still be uncommitted. Take the same slot locks
        // as Execute before reading time, outcome and version in fresh statements.
        // A move locks both slots and changes the version. Never accept a moved
        // row under the old lock, even if the submitted version happens to match.
        int[] keys;
        await using (var slot = Query(c,"""
            SELECT starts,court,version FROM club.coach_lessons($1,$2,$3) WHERE id=$4
            """,site.Tenant,site.Venue,start.UtcDateTime,id))
        await using (var row = await slot.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) throw new ClubFailure("denied");
            if (row.GetInt32(2)!=cmd.Version) throw new ClubFailure("stale");
            keys = SlotKeys(new(row.GetDateTime(0)),row.GetInt32(1),true);
        }
        await LockKeys(c,site,keys,ct);
        var lessons = await CoachLessons(c,site,start,rules,ct);
        var lesson = lessons.SingleOrDefault(l=>l.Entry.Id==id) ?? throw new ClubFailure("stale");
        if (lesson.Entry.Version!=cmd.Version || (lesson.Posted?.Sequence ?? 0)!=cmd.Sequence)
            throw new ClubFailure("stale");
        var rule = lesson.Posted?.RuleRevision ?? lesson.Estimate.RuleRevision;
        var reason = lesson.Estimate.Reason;
        if (correction)
        {
            if (lesson.Posted!.Amount==cmd.Amount) throw new ClubFailure("invalid");
            reason = cmd.Reason!;
        }
        else if (cmd.Action=="record_no_show")
        {
            if (cmd.Amount!=lesson.NoShowAmount) throw new ClubFailure("stale");
            reason = "no_show";
        }
        else if (!lesson.CanRecord || cmd.Amount!=lesson.Estimate.Amount) throw new ClubFailure("stale");
        if (rule is not int ruleId) throw new ClubFailure("stale");
        var next = cmd.Sequence.Value+1;
        await using var q = Query(c,"""
            INSERT INTO club.coach_accrual(tenant,venue,entry_id,sequence,request_id,fingerprint,entry_version,
                quote_version,rule_revision,fee,amount,reason)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
            """,site.Tenant,site.Venue,id,next,key,fingerprint,lesson.Entry.Version,lesson.QuoteVersion,
            ruleId,lesson.Estimate.Fee,cmd.Amount.Value,reason);
        if (await q.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("denied");
        return next;
    }

    private static async Task<List<object>> CoachJournal(NpgsqlConnection c,ClubSite site,
        CoachPayRequest cmd,CancellationToken ct)
    {
        if (cmd.Entry is not Guid id || id==Guid.Empty || cmd.Key!=null || cmd.Day!=null || cmd.Version!=null ||
            cmd.Revision!=null || cmd.From!=null || cmd.CoachId!=null || cmd.Terms!=null || cmd.Sequence!=null ||
            cmd.Amount!=null || cmd.Reason!=null) throw new ClubFailure("invalid");
        var history = new List<object>();
        await using var q = Query(c,"""
            SELECT a.sequence,a.reason,a.author,a.recorded_at,a.amount,a.amount-coalesce(prev.amount,0),
                a.entry_version,a.quote_version,a.fee,a.rule_revision,p.effective,p.terms,p.coach_id
            FROM club.coach_accrual a JOIN club.coach_policy p ON
                (p.tenant,p.venue,p.revision)=(a.tenant,a.venue,a.rule_revision)
            LEFT JOIN club.coach_accrual prev ON
                (prev.tenant,prev.venue,prev.entry_id,prev.sequence)=(a.tenant,a.venue,a.entry_id,a.previous)
            WHERE a.tenant=$1 AND a.venue=$2 AND a.entry_id=$3 AND a.sequence<$4
            ORDER BY a.sequence DESC LIMIT 12
            """,site.Tenant,site.Venue,id,cmd.Before ?? int.MaxValue);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            history.Add(new { sequence=r.GetInt32(0),reason=r.GetString(1),author=r.GetString(2),
                at=ClubRules.Local(new(r.GetDateTime(3))),amount=r.GetInt64(4),delta=r.GetInt64(5),
                version=r.GetInt32(6),quoteVersion=r.GetInt32(7),fee=r.GetInt64(8),ruleRevision=r.GetInt32(9),
                from=r.GetFieldValue<DateOnly>(10),terms=ReadTerms(r,11),
                personalCoach=r.IsDBNull(12) ? (int?)null : r.GetInt32(12) });
        return history;
    }
}
