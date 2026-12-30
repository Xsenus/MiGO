using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DisputeRequest(string Actor, string Action, Guid? Run, int? Revision, bool? Finance,
    string? Date, string? Start, string? Number, string? Stamp, string? Decision, int? Before)
{
    internal void Validate()
    {
        if (Actor is not ("owner" or "finance") || (Action == "save" && Actor != "owner"))
            throw new ClubFailure("denied");
        if (Action is not ("options" or "save" or "inspect" or "close" or "history") ||
            (Action == "options" ? Run != null || Revision != null : Run == null || Revision is not >= 0) ||
            (Action == "save") != (Finance != null) ||
            (Action != "history" && Before != null) || Before is <= 0)
            throw new ClubFailure("invalid");
        if (Action == "close")
        {
            if (Stamp is not { Length: 64 } || !Stamp.All(char.IsAsciiHexDigitLower) ||
                Decision is not ("reconciled" or "duplicate" or "corrected"))
                throw new ClubFailure("invalid");
        }
        else if (Stamp != null || Decision != null) throw new ClubFailure("invalid");
        if (Action is "options" or "save")
        {
            if (Number != null || Date != null || Start != null) throw new ClubFailure("invalid");
        }
        else if (Number is not { Length: > 0 and <= 42 } || Date == null || Start == null)
            throw new ClubFailure("invalid");
    }
}

internal sealed partial class ClubStore
{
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
                return Results.Json(new { run, rights.Revision, rights.Finance, rights.Permitted });
            }

            var slot = ClubRules.SlotTime(cmd.Date, cmd.Start);
            var target = FinanceCursor.Parse($"{cmd.Date}T{cmd.Start}/{cmd.Number}", slot, slot.AddHours(1));
            if (close)
            {
                var label = FormattableString.Invariant($"club:dispute:{site.Tenant}:{site.Venue}:{target.Ref}:{target.Seat}");
                await using var guard = Query(c, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))", label);
                await guard.ExecuteNonQueryAsync(ct);
                await RequireWebAccess(tx, access, ct, edit);
            }
            if (cmd.Action == "history")
            {
                var page = await DecisionHistory(c, site, target, cmd.Before, ct);
                await CommitWeb(tx, access, ct);
                return Results.Json(new { run, rights.Revision, entries = page.Take(10), hasEarlier = page.Count > 10 });
            }

            var facts = await ReadDispute(c, site, target, ct);
            var latest = (await DecisionHistory(c, site, target, null, ct)).FirstOrDefault();
            var closed = latest?.Stamp == facts.Stamp;
            if (close)
            {
                if (cmd.Stamp != facts.Stamp) throw new ClubFailure("changed");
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
                        checked((latest?.Sequence ?? 0) + 1), slot.UtcDateTime, Convert.FromHexString(facts.Stamp),
                        facts.Reason, facts.Flagged, cmd.Decision!, rights.Revision, cmd.Actor,
                        access.Scope.SubjectId, access.Session);
                    await insert.ExecuteNonQueryAsync(ct);
                    latest = (await DecisionHistory(c, site, target, null, ct)).FirstOrDefault();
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

    private static async Task<ResolutionFacts> ReadDispute(NpgsqlConnection c, ClubSite site, FinanceCursor target,
        CancellationToken ct)
    {
        await using var q = Query(c, "SELECT * FROM club.dispute_snapshot($1,$2,$3,$4,$5)",
            site.Tenant, site.Venue, target.Slot.UtcDateTime, target.Ref, target.Seat);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("changed");
        var facts = new ResolutionFacts(r.GetString(0), r.GetInt64(1), Convert.ToHexStringLower(r.GetFieldValue<byte[]>(2)));
        if (await r.ReadAsync(ct)) throw new ClubFailure("changed");
        return facts;
    }

    private static async Task<List<ResolutionEntry>> DecisionHistory(NpgsqlConnection c, ClubSite site,
        FinanceCursor target, int? before, CancellationToken ct)
    {
        var entries = new List<ResolutionEntry>(11);
        await using var q = Query(c, "SELECT * FROM club.dispute_log($1,$2,$3,$4,$5) ORDER BY sequence DESC",
            site.Tenant, site.Venue, target.Ref, target.Seat, (long?)before ?? long.MaxValue);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            entries.Add(new(r.GetInt32(0), ClubRules.Local(new DateTimeOffset(r.GetDateTime(1))),
                Convert.ToHexStringLower(r.GetFieldValue<byte[]>(2)), r.GetString(3), r.GetInt64(4), r.GetString(5),
                r.GetInt32(6), r.GetString(7), r.GetBoolean(8), ClubRules.Local(new DateTimeOffset(r.GetDateTime(9)))));
        return entries;
    }
}
