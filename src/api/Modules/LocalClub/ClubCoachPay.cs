using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CoachPayRequest(string Actor, string Action, Guid? Run, DateOnly? Day,
    Guid? Key, int? Revision, DateOnly? From, int? CoachId, CoachTerms? Terms, int? Before,
    Guid? Entry, int? Version, int? Sequence, long? Amount, string? Reason)
{
    // Keep the serialized input of existing persisted command fingerprints byte-for-byte unchanged.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lookup { get; init; }
}

internal sealed partial class ClubStore
{
    internal async Task<IResult> CoachPay(HttpContext http, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<CoachPayRequest>(ct);
            if (cmd?.Actor != "owner") throw new ClubFailure("denied");
            bool statement = cmd.Action=="statement";
            bool checking = cmd.Action=="lookup";
            if (checking != (cmd.Lookup is not null)) throw new ClubFailure("invalid");
            bool write = !statement && !checking && cmd.Action is not ("read" or "journal");
            if ((write || checking || cmd.Run.HasValue) && cmd.Run != run) throw new ClubFailure("reset");
            var reference = checking ? CoachPayReceipt.Parse(cmd) : null;
            await using var c = await data.OpenConnectionAsync(ct);
            // A multi-day statement must see a single snapshot even when a lesson
            // moves between two days while the projection is being read.
            await using var tx = await c.BeginTransactionAsync(statement
                ? System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.ReadCommitted,ct);
            var access = await BindWeb(tx,cmd.Actor,http,ct) ?? throw new ClubFailure("denied");
            var site = ClubSite.Home;
            // Keep rule changes ordered, including stale-write detection and replay.
            var gate = write ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
            await using (var guard = Query(c,$"SELECT {gate}(hashtextextended($1,0))",site.Lock("coach-pay")))
                await guard.ExecuteNonQueryAsync(ct);
            await RequireWebAccess(tx,access,ct,write);
            await using (var exists = Query(c,"SELECT to_regclass('club.coach_policy') IS NOT NULL"))
                if (await exists.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("upgrade_required");
            if (!access.Staff) throw new ClubFailure("denied");
            var coachPayPartition = CalendarPartition.For(access.Scope);
            if (reference is not null)
            {
                var saved = await FindCoachOperation(c, site, reference, ct);
                await CommitWeb(tx,access,ct);
                return Results.Json(new { run, coachPayPartition, cmd.Key, cmd.Lookup, saved });
            }
            var midnight = ClubRules.Midnight(await Now(c,ct));
            var today = DateOnly.FromDateTime(midnight.Date);
            var day = cmd.Day ?? today;
            if (day < today.AddDays(-365) || day > today.AddDays(365) || cmd.Before is <= 0)
                throw new ClubFailure("invalid");
            if (statement)
            {
                var report = await CoachStatement(c,site,cmd,midnight,today,ct);
                await CommitWeb(tx,access,ct);
                return Results.Json(new {run,report});
            }
            int revision;
            await using (var latest = Query(c,"""
                SELECT coalesce(max(revision),0) FROM club.coach_policy WHERE tenant=$1 AND venue=$2
                """,site.Tenant,site.Venue))
                revision = (int)(await latest.ExecuteScalarAsync(ct))!;
            if (cmd.Action=="journal")
            {
                var journal = await CoachJournal(c,site,cmd,ct);
                await CommitWeb(tx,access,ct);
                return Results.Json(new { run,journal });
            }
            bool posting = cmd.Action is "record" or "record_no_show" or "correct";
            if (!posting && (cmd.Entry!=null || cmd.Version!=null || cmd.Sequence!=null ||
                cmd.Amount!=null || cmd.Reason!=null)) throw new ClubFailure("invalid");
            if (write && !posting)
            {
                var saved = await SaveCoachTerms(c,site,cmd,revision,today,ct);
                await CommitWeb(tx,access,ct,true);
                return Results.Json(new { run, saved });
            }
            if (!posting && (cmd.Key.HasValue || cmd.Revision.HasValue) ||
                cmd.From.HasValue || cmd.CoachId.HasValue || cmd.Terms != null)
                throw new ClubFailure("invalid");
            var rules = new List<CoachPolicy>();
            await using (var q = Query(c,"""
                SELECT DISTINCT ON (coach_id) revision,coach_id,effective,terms FROM club.coach_policy
                WHERE tenant=$1 AND venue=$2 AND effective<=$3
                ORDER BY coach_id,effective DESC,revision DESC LIMIT 501
                """,site.Tenant,site.Venue,day))
            await using (var r = await q.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct))
                    rules.Add(new(site,r.GetInt32(0),r.IsDBNull(1) ? null : r.GetInt32(1),
                        r.GetFieldValue<DateOnly>(2),ReadTerms(r,3)));
            if (rules.Count > 500) throw new ClubFailure("limit");
            var start = midnight.AddDays(day.DayNumber-today.DayNumber);
            if (posting)
            {
                var saved = await PostCoachPay(c,site,start,rules,cmd,revision,ct);
                await CommitWeb(tx,access,ct,true);
                return Results.Json(new { run,saved });
            }
            var history = new List<object>();
            await using (var q = Query(c,"""
                SELECT revision,coach_id,effective,terms,author,recorded_at FROM club.coach_policy
                WHERE tenant=$1 AND venue=$2 AND revision<$3 ORDER BY revision DESC LIMIT 12
                """,site.Tenant,site.Venue,cmd.Before ?? int.MaxValue))
            await using (var r = await q.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct))
                    history.Add(new { revision=r.GetInt32(0), coachId=r.IsDBNull(1) ? (int?)null : r.GetInt32(1),
                        from=r.GetFieldValue<DateOnly>(2), terms=ReadTerms(r,3), author=r.GetString(4),
                        at=ClubRules.Local(new(r.GetDateTime(5))) });
            var lessons = await CoachLessons(c,site,start,rules,ct);
            var preview = new {
                rows=lessons.Select(l=>new { l.Entry.Id, number=ClubEntry.Reference(l.Entry.Number), l.Entry.CoachId,
                    l.Entry.Version,l.Entry.Status,l.Entry.Payment,start=ClubRules.Time(ClubRules.Local(l.Entry.Starts)),
                    l.Entry.Court,l.QuoteVersion,l.TariffRevision,l.Estimate,l.Posted,l.CanRecord,l.NoShowAmount }),
                total=lessons.Sum(l=>l.Estimate.Amount ?? 0),
                recorded=lessons.Sum(l=>l.Posted?.Amount ?? 0)
            };
            await CommitWeb(tx,access,ct);
            return Results.Json(new { run, coachPayPartition, today, day, revision, history, preview,
                effective=rules.Select(p=>new { p.Revision,p.CoachId,p.From,p.Terms }) });
        }
        catch (JsonException) { return Results.Json(new { error="invalid" },statusCode:400); }
        catch (ClubFailure e)
        {
            var status = e.Code switch { "denied"=>403, "invalid"=>400, "limit"=>413, _=>409 };
            return Results.Json(new { error=e.Code },statusCode:status);
        }
        catch (NpgsqlException) { return Results.Json(new { error="unavailable" },statusCode:503); }
    }

    private static CoachTerms? ReadTerms(NpgsqlDataReader r,int column)
    {
        if (r.IsDBNull(column)) return null;
        try
        {
            var terms = JsonSerializer.Deserialize<CoachTerms>(r.GetString(column))
                ?? throw new ClubFailure("inconsistent");
            terms.Validate();
            return terms;
        }
        catch (JsonException) { throw new ClubFailure("inconsistent"); }
        catch (ClubFailure e) when (e.Code=="invalid") { throw new ClubFailure("inconsistent"); }
    }

    private static async Task<int> SaveCoachTerms(NpgsqlConnection c,ClubSite site,CoachPayRequest cmd,
        int revision,DateOnly today,CancellationToken ct)
    {
        if (cmd.Key is not Guid key || key == Guid.Empty || cmd.Revision is not >= 0 ||
            cmd.Action is not ("set" or "stop") || (cmd.Action=="set") != (cmd.Terms != null) ||
            cmd.From is not DateOnly first || cmd.CoachId is <= 0 || cmd.Day != null || cmd.Before != null)
            throw new ClubFailure("invalid");
        cmd.Terms?.Validate();
        // The run changes on restart, but a saved operation still belongs to the same owner.
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd with { Run=null }));
        await using (var lookup = Query(c,"""
            SELECT revision,fingerprint FROM club.coach_policy
            WHERE tenant=$1 AND venue=$2 AND staff_id=club.staff_id() AND request_id=$3
            """,site.Tenant,site.Venue,key))
        await using (var r = await lookup.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct))
            {
                if (!r.GetFieldValue<byte[]>(1).SequenceEqual(fingerprint)) throw new ClubFailure("invalid");
                return r.GetInt32(0);
            }
        if (cmd.Revision != revision) throw new ClubFailure("stale");
        if (first < today || first > today.AddDays(365)) throw new ClubFailure("invalid");
        if (cmd.CoachId is int coach)
        {
            await using var q = Query(c,"""
                SELECT 1 FROM club.staff_assignment WHERE tenant=$1 AND venue=$2 AND actor='coach'
                    AND staff_id=$3 AND (enabled OR $4) FOR SHARE
                """,site.Tenant,site.Venue,coach,cmd.Action=="stop");
            if (await q.ExecuteScalarAsync(ct) is null) throw new ClubFailure("invalid");
        }
        await using var insert = Query(c,"""
            INSERT INTO club.coach_policy(tenant,venue,revision,request_id,fingerprint,coach_id,effective,terms)
            VALUES ($1,$2,$3,$4,$5,nullif($6,0),$7,nullif($8::jsonb,'null'::jsonb))
            """,site.Tenant,site.Venue,revision+1,key,fingerprint,cmd.CoachId ?? 0,first,JsonSerializer.Serialize(cmd.Terms));
        if (await insert.ExecuteNonQueryAsync(ct)!=1) throw new ClubFailure("denied");
        return revision+1;
    }

    private sealed record PostedPay(int Sequence,int RuleRevision,long Fee,long Amount,string Reason,string Outcome);
    private sealed record PayLesson(ClubEntry Entry,int QuoteVersion,int TariffRevision,CoachEstimate Estimate,
        PostedPay? Posted,bool CanRecord,long? NoShowAmount,long? OriginalAmount);

    private static async Task<List<PayLesson>> CoachLessons(NpgsqlConnection c,ClubSite site,DateTimeOffset start,
        List<CoachPolicy> rules,CancellationToken ct,int dayCount=1)
    {
        if (dayCount is < 1 or > 31) throw new ClubFailure("invalid");
        var rows = new List<PayLesson>();
        var now = await Now(c,ct);
        await using var q = Query(c,"""
            WITH lessons AS MATERIALIZED (
                SELECT day_rows.* FROM generate_series(0,$4::int-1) AS d(n)
                CROSS JOIN LATERAL club.coach_lessons($1,$2,$3::timestamptz+d.n*interval '24 hours') day_rows
                LIMIT 501
            )
            SELECT l.id,l.number,l.starts,l.court,l.coach_id,l.price,l.status,l.payment,l.version,
                l.quote_version,l.tariff_revision,l.consistent,t.rules,l.profile,
                recent.sequence,recent.rule_revision,recent.fee,recent.amount,recent.reason,
                original.reason,recent.entry_version,recent.quote_version,
                t.base_day,t.base_evening,t.evening_from,t.base_coach,
                original.amount,original.rule_revision,original.fee,original.entry_version,original.quote_version,
                original.recorded_at,basis.coach_id,basis.effective,basis.terms
            FROM lessons l
            LEFT JOIN club.tariff_log t ON t.tenant=$1 AND t.venue=$2 AND t.revision=l.tariff_revision
            LEFT JOIN LATERAL (
                SELECT * FROM club.coach_accrual a WHERE (a.tenant,a.venue,a.entry_id)=($1,$2,l.id)
                ORDER BY sequence DESC LIMIT 1
            ) recent ON true
            LEFT JOIN club.coach_accrual original ON (original.tenant,original.venue,original.entry_id,original.sequence)
                =($1,$2,l.id,1)
            LEFT JOIN club.coach_policy basis ON (basis.tenant,basis.venue,basis.revision)
                =(original.tenant,original.venue,original.rule_revision)
            ORDER BY l.starts,l.id
            """,site.Tenant,site.Venue,start.UtcDateTime,dayCount);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (rows.Count==500) throw new ClubFailure("limit");
            if (r.IsDBNull(11) || !r.GetBoolean(11) || r.IsDBNull(12)) throw new ClubFailure("inconsistent");
            var entry = new ClubEntry(r.GetGuid(0),r.GetInt64(1),r.GetString(13),new(r.GetDateTime(2)),r.GetInt32(3),
                true,r.GetInt64(5),r.GetString(6),r.GetString(7),r.GetInt32(8),r.GetInt32(4));
            var sheet = new TariffSheet(r.GetInt32(10),JsonSerializer.Deserialize<ClubRate[]>(r.GetString(12))!)
            {
                HistoricalBase=new(r.GetInt64(22),r.GetInt64(23),r.GetInt32(24),r.GetInt64(25))
            };
            PostedPay? posted = null;
            if (!r.IsDBNull(14))
            {
                if (r.IsDBNull(26) || r.IsDBNull(33)) throw new ClubFailure("inconsistent");
                posted = new(r.GetInt32(14),r.GetInt32(15),r.GetInt64(16),r.GetInt64(17),r.GetString(18),r.GetString(19));
                if (r.GetInt32(20)!=entry.Version || r.GetInt32(21)!=r.GetInt32(9) ||
                    r.GetInt32(27)!=posted.RuleRevision || r.GetInt64(28)!=posted.Fee ||
                    r.GetInt32(29)!=entry.Version || r.GetInt32(30)!=r.GetInt32(9))
                    throw new ClubFailure("inconsistent");
                var saved = new CoachPolicy(site,posted.RuleRevision,r.IsDBNull(32) ? null : r.GetInt32(32),
                    r.GetFieldValue<DateOnly>(33),ReadTerms(r,34));
                CoachCompensation.VerifyOriginal(site,entry,saved,posted.Fee,new(r.GetDateTime(31)),
                    posted.Outcome,r.GetInt64(26));
            }
            var estimate = CoachCompensation.Estimate(site,entry,r.GetInt32(10),sheet,rules,now,posted?.Outcome=="no_show");
            if (posted != null && posted.Fee!=estimate.Fee) throw new ClubFailure("inconsistent");
            // Confirmed lessons are still movable or attendable until the end of the hour.
            var ended = now >= entry.Starts.AddHours(1);
            var canRecord = posted is null && (entry.Status!="confirmed" || ended) && estimate.Amount.HasValue;
            long? noShow = posted is null && entry.Status=="confirmed" && ended
                ? CoachCompensation.Estimate(site,entry,sheet.Revision,sheet,rules,now,true).Amount : null;
            rows.Add(new(entry,r.GetInt32(9),sheet.Revision,estimate,posted,canRecord,noShow,
                posted is null ? null : r.GetInt64(26)));
        }
        return rows;
    }
}
