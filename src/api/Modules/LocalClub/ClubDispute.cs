using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DisputeRequest(string Actor, string Action, Guid? Run, int? Revision, bool? Finance,
    string? Date, string? Start, string? Number, string? Stamp, string? Decision, int? Before,
    string? Filter = null, string? After = null, bool? Track = null, int? Sequence = null, string? Proof = null)
{
    internal void Validate()
    {
        if (Actor is not ("owner" or "finance") || (Action == "save" && Actor != "owner"))
            throw new ClubFailure("denied");
        if (Action == "cases" && Actor != "owner") throw new ClubFailure("denied");
        if (Track != null && (Track != true || Action is not ("options" or "save" or "inspect")))
            throw new ClubFailure("invalid");
        if (Action == "lookup" || Sequence != null || Proof != null)
        {
            if (Action is not ("lookup" or "close") || Sequence is not > 0 ||
                Proof is not { Length: 64 } || !Proof.All(char.IsAsciiHexDigitLower))
                throw new ClubFailure("invalid");
        }
        if (Action is not ("options" or "save" or "inspect" or "close" or "history" or "cases" or "lookup") ||
            (Action == "options" ? Run != null || Revision != null : Run == null || Revision is not >= 0) ||
            (Action == "save") != (Finance != null) ||
            (Action == "cases"
                ? Filter is not ("waiting" or "new" or "reopened" or "closed") || After is not { Length: <= 59 }
                : Filter != null || After != null) ||
            (Action != "history" && Before != null) || Before is <= 0)
            throw new ClubFailure("invalid");
        if (Action == "close")
        {
            if (Stamp is not { Length: 64 } || !Stamp.All(char.IsAsciiHexDigitLower) ||
                Decision is not ("reconciled" or "duplicate" or "corrected"))
                throw new ClubFailure("invalid");
        }
        else if (Stamp != null || Decision != null) throw new ClubFailure("invalid");
        if (Action == "lookup")
        {
            if (Number is not { Length: > 0 and <= 42 } || Date != null || Start != null)
                throw new ClubFailure("invalid");
        }
        else if (Action == "cases")
        {
            if (Number != null || Start != null) throw new ClubFailure("invalid");
        }
        else if (Action is "options" or "save")
        {
            if (Number != null || Date != null || Start != null) throw new ClubFailure("invalid");
        }
        else if (Number is not { Length: > 0 and <= 42 } || Date == null || Start == null)
            throw new ClubFailure("invalid");
    }
}

internal sealed partial class ClubStore
{
    // Opaque correlation only. D2, the current permission and the historical author's
    // assignment decide access. No session or financial facts are stored by the tab.
    internal static string DecisionProof(Guid partition, string number, int sequence, int rule,
        string stamp, string decision)
    {
        var fields = FormattableString.Invariant($"dispute/v1/{partition:D}/{number}/{sequence}/{rule}/{stamp}/{decision}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(fields)));
    }

    private sealed record ResolutionRights(int Revision, bool Finance, bool Permitted);
    private sealed record ResolutionFacts(string Reason, long Flagged, string Stamp);
    private sealed record ResolutionEntry(int Sequence, DateTimeOffset Slot, [property: JsonIgnore] string Stamp,
        string Reason, long Flagged, string Decision, int Rule, string Actor, bool Own, DateTimeOffset Recorded);

    internal async Task<IResult> Dispute(HttpContext http, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<DisputeRequest>(ct) ?? throw new ClubFailure("invalid");
            cmd.Validate();
            var save = cmd.Action == "save";
            var close = cmd.Action == "close";
            // A finance assignment never receives generic edit privileges.
            var edit = cmd.Actor == "owner" && (save || close);
            var site = ClubSite.Home;
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var access = await BindWeb(tx, cmd.Actor, http, ct) ?? throw new ClubFailure("denied");
            if (!access.Staff) throw new ClubFailure("denied");
            if (cmd.Action != "options" && cmd.Run != run) throw new ClubFailure("reset");
            await using (var exists = Query(c, "SELECT to_regclass('club.dispute_decision') IS NOT NULL"))
                if (await exists.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("upgrade_required");

            // Serialize a revocation against both decision and history reads.
            var gate = save ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
            await using (var guard = Query(c, $"SELECT {gate}(hashtextextended($1,0))", $"club:dispute:{site.Tenant}"))
                await guard.ExecuteNonQueryAsync(ct);
            await RequireWebAccess(tx, access, ct, edit);
            ResolutionRights rights;
            await using (var q = Query(c, "SELECT * FROM club.dispute_rights($1,$2)", site.Tenant, site.Venue))
            await using (var row = await q.ExecuteReaderAsync(ct))
            {
                if (!await row.ReadAsync(ct)) throw new ClubFailure("denied");
                rights = new(row.GetInt32(0), row.GetBoolean(1), row.GetBoolean(2));
            }
            if (!rights.Permitted && cmd.Action != "options") throw new ClubFailure("denied");
            if (cmd.Action != "options" && rights.Revision != cmd.Revision) throw new ClubFailure("stale");
            var partition = CalendarPartition.For(access.Scope);
            if (cmd.Action is "options" or "save")
            {
                if (save && cmd.Finance != rights.Finance)
                {
                    rights = new(checked(rights.Revision + 1), cmd.Finance!.Value, true);
                    await using var change = Query(c, """
                        INSERT INTO club.dispute_policy(tenant,tenant_id,revision,finance,account_id,session_id)
                        VALUES($1,$2,$3,$4,$5,$6)
                        """, site.Tenant, access.Scope.Scope.TenantId, rights.Revision, rights.Finance,
                        access.Scope.SubjectId, access.Session);
                    await change.ExecuteNonQueryAsync(ct);
                }
                await CommitWeb(tx, access, ct, edit);
                if (cmd.Track == true)
                    return Results.Json(new { run, rights.Revision, rights.Finance, rights.Permitted,
                        disputePartition = rights.Permitted ? (Guid?)partition : null });
                return Results.Json(new { run, rights.Revision, rights.Finance, rights.Permitted });
            }

            if (cmd.Action == "cases")
            {
                var result = await DisputeCases(c, cmd, run, rights.Revision, ct);
                await CommitWeb(tx, access, ct);
                return Results.Json(result);
            }

            var lookup = cmd.Action == "lookup";
            var slot = lookup ? default : ClubRules.SlotTime(cmd.Date, cmd.Start);
            var target = FinanceCursor.FromNumber(cmd.Number!, slot);
            if (cmd.Action == "history")
            {
                var page = await DecisionHistory(c, site, target, cmd.Before, 11, ct);
                await CommitWeb(tx, access, ct);
                return Results.Json(new { run, rights.Revision, entries = page.Take(10), hasEarlier = page.Count > 10 });
            }

            // Both SQL functions are VOLATILE. A close must not commit between
            // reading the current evidence and the decision for that same seat.
            var label = FormattableString.Invariant($"club:dispute:{site.Tenant}:{site.Venue}:{target.Ref}:{target.Seat}");
            var recordGate = close ? "pg_advisory_xact_lock" : "pg_advisory_xact_lock_shared";
            await using (var guard = Query(c, $"SELECT {recordGate}(hashtextextended($1,0))", label))
                await guard.ExecuteNonQueryAsync(ct);
            if (lookup)
            {
                // Read one exact historical position, including after a move or later evidence.
                // A missing entry cannot prove that the close failed.
                var sequence = cmd.Sequence!.Value;
                var entry = (await DecisionHistory(c, site, target, (long)sequence + 1, 1, ct)).SingleOrDefault();
                var saved = entry is { Own: true } && entry.Actor == cmd.Actor && entry.Sequence == sequence &&
                    entry.Rule <= rights.Revision && DecisionProof(partition, cmd.Number!, sequence,
                        entry.Rule, entry.Stamp, entry.Decision) == cmd.Proof;
                await CommitWeb(tx, access, ct);
                return Results.Json(new { run, rights.Revision, disputePartition = partition,
                    cmd.Number, sequence, cmd.Proof, saved });
            }
            if (close) await RequireWebAccess(tx, access, ct, edit);
            var (facts, latest) = await ReadDispute(c, site, target, ct);
            var closed = latest?.Stamp == facts.Stamp;
            var position = closed ? latest!.Sequence : checked((latest?.Sequence ?? 0) + 1);
            string Proof(string choice) => DecisionProof(partition, cmd.Number!, position, rights.Revision, facts.Stamp, choice);
            if (cmd.Track == true)
            {
                await CommitWeb(tx, access, ct);
                return Results.Json(new { run, rights.Revision, cmd.Date, cmd.Start, cmd.Number,
                    facts.Reason, facts.Flagged, facts.Stamp, closed, resolution = closed ? latest : null,
                    tracking = closed ? null : new { disputePartition = partition, sequence = position,
                        reconciled = Proof("reconciled"), duplicate = Proof("duplicate"), corrected = Proof("corrected") } });
            }
            if (close)
            {
                if (cmd.Stamp != facts.Stamp) throw new ClubFailure("changed");
                if (cmd.Proof != null && (cmd.Sequence != position || cmd.Proof != Proof(cmd.Decision!) ||
                    (closed && latest!.Rule != rights.Revision))) throw new ClubFailure("stale");
                if (closed)
                {
                    if (!latest!.Own || latest.Decision != cmd.Decision) throw new ClubFailure("stale");
                }
                else
                {
                    await using var insert = Query(c, """
                        INSERT INTO club.dispute_decision(tenant,venue,tenant_id,entry_ref,seat,sequence,slot,stamp,
                            reason,flagged,decision,rule,actor,staff_id,account_id,session_id)
                        VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,club.staff_id(),$14,$15)
                        """, site.Tenant, site.Venue, access.Scope.Scope.TenantId, target.Ref, target.Seat,
                        position, slot.UtcDateTime, Convert.FromHexString(facts.Stamp),
                        facts.Reason, facts.Flagged, cmd.Decision!, rights.Revision, cmd.Actor,
                        access.Scope.SubjectId, access.Session);
                    await insert.ExecuteNonQueryAsync(ct);
                    latest = (await DecisionHistory(c, site, target, null, 1, ct)).SingleOrDefault();
                    if (latest?.Stamp != facts.Stamp || !latest.Own || latest.Decision != cmd.Decision)
                        throw new ClubFailure("changed");
                    closed = true;
                }
            }
            await CommitWeb(tx, access, ct, edit);
            return Results.Json(new { run, rights.Revision, cmd.Date, cmd.Start, cmd.Number,
                facts.Reason, facts.Flagged, facts.Stamp, closed, resolution = closed ? latest : null });
        }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure e)
        {
            return Results.Json(new { error = e.Code }, statusCode: e.Code switch
            {
                "denied" => 403, "invalid" => 400, "changed" or "reset" or "stale" or "upgrade_required" => 409, _ => 503
            });
        }
        catch (PostgresException e) when (e.SqlState is "23505" or "40001" or "42501")
        {
            return Results.Json(new { error = "changed" }, statusCode: 409);
        }
        catch (NpgsqlException) { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
    }

    private sealed record DisputeRow(string Number, string Date, string Start, string Reason, string Status);

    private static async Task<object> DisputeCases(NpgsqlConnection c, DisputeRequest cmd, Guid run, int revision,
        CancellationToken ct)
    {
        var today = ClubRules.Midnight(await Now(c,ct));
        var days = Enumerable.Range(0,7).Select(i => ClubRules.Date(today.AddDays(i))).ToArray();
        int offset = cmd.Date == null ? 0 : Array.IndexOf(days,cmd.Date);
        if (offset < 0) throw new ClubFailure("invalid");
        var first = today.AddDays(offset);
        if (cmd.Date != null) days = [cmd.Date];
        var until = first.AddDays(days.Length);
        var cursor = FinanceCursor.Parse(cmd.After!,first,until);
        var site = ClubSite.Home;
        var rows = new List<DisputeRow>(10);
        string? last = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            await using var q = Query(c, """
                SELECT slot,ref,seat,reason,status FROM club.owner_dispute_page($1,$2,$3,$4,$5,$6,$7,$8,$9)
                ORDER BY slot,ref,seat LIMIT 11
                """, site.Tenant,site.Venue,revision,first.UtcDateTime,until.UtcDateTime,cursor.Slot.UtcDateTime,
                cursor.Ref,cursor.Seat,cmd.Filter!);
            await using var reader = await q.ExecuteReaderAsync(budget.Token);
            while (rows.Count < 10 && await reader.ReadAsync(budget.Token))
            {
                var local = ClubRules.Local(new DateTimeOffset(reader.GetDateTime(0)));
                var entry = reader.GetInt64(1);
                var seat = reader.GetInt64(2);
                var number = seat == 0 ? ClubEntry.Reference(entry) : FormattableString.Invariant($"OP-{entry:0000}-{seat}");
                var date = ClubRules.Date(local);
                var start = ClubRules.Time(local);
                var reason = reader.GetString(3);
                rows.Add(new(number,date,start,reason == "receipt" ? reason : Cause(reason),reader.GetString(4)));
                last = $"{date}T{start}/{number}";
            }
            var more = rows.Count == 10 && await reader.ReadAsync(budget.Token);
            return new { run, revision, cmd.Filter, days, page = new PageInfo(cmd.After!,last,more), rows };
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            throw new ClubFailure("upgrade_required");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new ClubFailure("unavailable");
        }
    }

    private static async Task<(ResolutionFacts Facts, ResolutionEntry? Latest)> ReadDispute(
        NpgsqlConnection c, ClubSite site, FinanceCursor target, CancellationToken ct)
    {
        await using var q = Query(c, """
            SELECT s.reason,s.flagged,s.stamp,h.*
            FROM club.dispute_snapshot($1,$2,$3,$4,$5) s
            LEFT JOIN (
                SELECT * FROM club.dispute_log($1,$2,$4,$5,$6) ORDER BY sequence DESC LIMIT 1
            ) h ON true
            """, site.Tenant, site.Venue, target.Slot.UtcDateTime, target.Ref, target.Seat, long.MaxValue);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("changed");
        var facts = new ResolutionFacts(r.GetString(0), r.GetInt64(1), Convert.ToHexStringLower(r.GetFieldValue<byte[]>(2)));
        var latest = r.IsDBNull(3) ? null : ReadResolution(r, 3);
        if (await r.ReadAsync(ct)) throw new ClubFailure("changed");
        return (facts, latest);
    }

    private static ResolutionEntry ReadResolution(NpgsqlDataReader r, int offset) =>
        new(r.GetInt32(offset), ClubRules.Local(new DateTimeOffset(r.GetDateTime(offset + 1))),
            Convert.ToHexStringLower(r.GetFieldValue<byte[]>(offset + 2)), r.GetString(offset + 3),
            r.GetInt64(offset + 4), r.GetString(offset + 5), r.GetInt32(offset + 6), r.GetString(offset + 7),
            r.GetBoolean(offset + 8), ClubRules.Local(new DateTimeOffset(r.GetDateTime(offset + 9))));

    private static async Task<List<ResolutionEntry>> DecisionHistory(NpgsqlConnection c, ClubSite site,
        FinanceCursor target, long? before, int limit, CancellationToken ct)
    {
        var entries = new List<ResolutionEntry>(limit);
        await using var q = Query(c, "SELECT * FROM club.dispute_log($1,$2,$3,$4,$5) ORDER BY sequence DESC LIMIT $6",
            site.Tenant, site.Venue, target.Ref, target.Seat, before ?? long.MaxValue, limit);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) entries.Add(ReadResolution(r, 0));
        return entries;
    }
}
