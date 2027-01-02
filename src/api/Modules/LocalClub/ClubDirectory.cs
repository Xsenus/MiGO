using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DirectoryRequest(string Actor, string Action, Guid? Run, string? Subject,
    int? Revision, string? Reason, Guid? Key, string? Before = null, bool? Track = null, Guid? CardPartition = null);

internal sealed record DirectoryOutcome(string Subject, int Revision, bool Archived);

internal sealed record DirectoryPage(object[] Entries, string? Earlier);

internal sealed partial class ClubStore
{
    private static string PagePrefix(string subject, int revision, string part) =>
        FormattableString.Invariant($"{subject}/{revision}/{part}/");

    internal static (DateTime Slot, long Number) DirectoryPosition(DirectoryRequest cmd)
    {
        if (cmd.Actor is not ("admin" or "owner") || cmd.Subject is not ("player" or "guest"))
            throw new ClubFailure("denied");
        if (cmd.Run is null || cmd.Key != null || cmd.Reason != null || cmd.Revision is not > 0 ||
            cmd.Action is not ("events" or "visits") || cmd.Before is not { Length: > 0 and <= 80 })
            throw new ClubFailure("invalid");
        var prefix = PagePrefix(cmd.Subject, cmd.Revision.Value, cmd.Action);
        if (!cmd.Before.StartsWith(prefix, StringComparison.Ordinal)) throw new ClubFailure("invalid");
        var after = cmd.Before[prefix.Length..];
        if (cmd.Action == "events")
        {
            if (!int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ||
                version <= 2 || version > cmd.Revision.Value || version.ToString(CultureInfo.InvariantCulture) != after)
                throw new ClubFailure("invalid");
            return (DateTime.UnixEpoch, version);
        }
        var cursor = FinanceCursor.Parse(after, DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        if (cursor.Seat != 0 || cursor.Ref == 0) throw new ClubFailure("invalid");
        return (cursor.Slot.UtcDateTime, cursor.Ref);
    }

    internal static DirectoryPage DirectorySlice(string subject, int revision, string part, string raw)
    {
        var visits = part == "visits";
        var limit = visits ? 5 : 6;
        using var rows = JsonDocument.Parse(raw);
        var entries = new List<object>(limit);
        string? last = null;
        foreach (var item in rows.RootElement.EnumerateArray().Take(limit))
        {
            if (visits)
            {
                var number = item.GetProperty("number").GetInt64();
                var starts = item.GetProperty("starts").GetDateTimeOffset();
                last = FormattableString.Invariant($"{ClubRules.Local(starts):yyyy-MM-ddTHH:mm}/{ClubEntry.Reference(number)}");
                // Preserve the original wire type except for references JS cannot represent exactly.
                entries.Add(new { number = number > 9007199254740991L ? (object)number.ToString(CultureInfo.InvariantCulture) : number,
                    starts, court = item.GetProperty("court").GetInt32(), status = item.GetProperty("status").GetString(),
                    game = item.GetProperty("game").GetBoolean() });
            }
            else
            {
                var version = item.GetProperty("revision").GetInt32();
                last = version.ToString(CultureInfo.InvariantCulture);
                entries.Add(new { revision = version, at = item.GetProperty("at").GetDateTimeOffset(),
                    actor = item.GetProperty("actor").GetString(), reason = item.GetProperty("reason").GetString() });
            }
        }
        return new(entries.ToArray(), rows.RootElement.GetArrayLength() > limit
            ? PagePrefix(subject, revision, part) + last : null);
    }

    private static async Task<DirectoryPage> EarlierItems(NpgsqlConnection c, DirectoryRequest cmd, CancellationToken ct)
    {
        var (slot, number) = DirectoryPosition(cmd);
        await using var q = Query(c, "SELECT revision,items FROM club.customer_history(1,1,$1,$2,$3,$4)",
            cmd.Subject!, cmd.Action, slot, number);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
        if (r.GetInt32(0) != cmd.Revision) throw new ClubFailure("stale");
        return DirectorySlice(cmd.Subject!, r.GetInt32(0), cmd.Action, r.GetString(1));
    }

    internal static Guid DirectoryLookup(DirectoryRequest cmd, Guid currentRun, Guid? partition)
    {
        if (partition is null || cmd.CardPartition != partition || cmd.Actor is not ("owner" or "admin"))
            throw new ClubFailure("denied");
        if (cmd.Run != currentRun) throw new ClubFailure("reset");
        if (cmd.Action != "lookup" || cmd.Key is not { } key || key == Guid.Empty || cmd.Track is not null ||
            cmd.Subject is not null || cmd.Revision is not null || cmd.Reason is not null || cmd.Before is not null)
            throw new ClubFailure("invalid");
        return key;
    }

    private static async Task<DirectoryOutcome?> CardOutcome(NpgsqlConnection c, Guid key, CancellationToken ct)
    {
        // Wait for an in-flight change_card, then read a new READ COMMITTED snapshot.
        await using (var guard = Query(c, """
            SELECT pg_advisory_xact_lock_shared(hashtextextended('club:card:'||club.actor()||$1::uuid::text,0))
            """, key))
            await guard.ExecuteNonQueryAsync(ct);
        await using var q = Query(c, "SELECT * FROM club.card_outcome(1,1,$1)", key);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var outcome = new DirectoryOutcome(r.GetString(0), r.GetInt32(1), r.GetBoolean(2));
        if (outcome.Subject is not ("player" or "guest") || outcome.Revision < 2 ||
            outcome.Archived != (outcome.Revision % 2 == 0) || await r.ReadAsync(ct))
            throw new ClubFailure("invalid");
        return outcome;
    }

    private static async Task<string[]> Profiles(NpgsqlConnection c, CancellationToken ct)
    {
        await using var q = Query(c, "SELECT ARRAY(SELECT club.available_profiles(1,1))");
        return (string[])(await q.ExecuteScalarAsync(ct))!;
    }

    private static async Task RequireActive(NpgsqlConnection c, string subject, CancellationToken ct)
    {
        await using var q = Query(c, "SELECT club.admit_profile(1,1,$1)", subject);
        if (await q.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("stale");
    }

    internal async Task<IResult> People(HttpContext http, ClubSignIn auth, Guid run, CancellationToken ct)
    {
        try
        {
            var cmd = await http.Request.ReadFromJsonAsync<DirectoryRequest>(ct);
            if (cmd?.Actor is not ("owner" or "admin")) throw new ClubFailure("denied");
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var admission = await BindWeb(tx, cmd.Actor, http, ct);
            Guid? partition = admission is null ? null : CalendarPartition.For(admission.Scope);
            if (cmd.Track is not null && cmd.Action != "read" ||
                cmd.CardPartition is not null && cmd.Action is not ("archive" or "restore" or "lookup"))
                throw new ClubFailure("invalid");
            if (cmd.CardPartition is not null && cmd.CardPartition != partition)
                throw new ClubFailure("denied");
            // The old single-profile directory is only for players in personal sign-in mode.
            // Employee access must be changed on the specific assignment, never on a role.
            bool personal = http.RequestServices.GetRequiredService<ClubStaff>().Enabled;
            if (personal && cmd.Action is not ("read" or "lookup") && cmd.Subject is not ("player" or "guest"))
                throw new ClubFailure("denied");
            if (cmd.Action is "visits" or "events")
            {
                if (cmd.Run != run) throw new ClubFailure("reset");
                var page = await EarlierItems(c, cmd, ct);
                await CommitWeb(tx, admission, ct);
                return Results.Json(new { run, cmd.Actor, cmd.Subject, cmd.Revision, cmd.Action, cmd.Before,
                    page.Entries, page.Earlier });
            }
            if (cmd.Before != null) throw new ClubFailure("invalid");
            string result = "read";
            DirectoryOutcome? outcome = null;
            if (cmd.Action == "lookup")
            {
                var lookup = DirectoryLookup(cmd, run, partition);
                outcome = await CardOutcome(c, lookup, ct);
                result = outcome is null ? "missing" : "recorded";
            }
            else if (cmd.Track == true || cmd.CardPartition is not null)
            {
                if (partition is null) throw new ClubFailure("denied");
                await using var capability = Query(c, "SELECT to_regprocedure('club.card_outcome(int,int,uuid)') IS NOT NULL");
                if (await capability.ExecuteScalarAsync(ct) is not true)
                {
                    if (cmd.Action != "read") throw new ClubFailure("upgrade_required");
                    partition = null;
                }
            }
            if (cmd.Action is not ("read" or "lookup"))
            {
                if (cmd.Run != run) throw new ClubFailure("reset");
                if (cmd.Action is not ("archive" or "restore") || cmd.Subject is not { Length: > 0 } ||
                    cmd.Revision is not > 0 || cmd.Reason == null || cmd.Key is not Guid key)
                    throw new ClubFailure("invalid");
                await using var change = Query(c, "SELECT club.change_card(1,1,$1,$2,$3,$4,$5)",
                    cmd.Subject, cmd.Revision.Value, cmd.Action == "archive", cmd.Reason, key);
                result = await change.ExecuteScalarAsync(ct) as string ?? throw new ClubFailure("invalid");
                if (result is not ("applied" or "duplicate")) throw new ClubFailure(result);
            }
            var cards = new List<object>();
            await using (var q = Query(c, "SELECT * FROM club.directory_items(1,1)"))
            await using (var r = await q.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    if (personal && r.GetString(0) is not ("player" or "guest")) continue;
                    var subject = r.GetString(0);
                    var revision = r.GetInt32(2);
                    var events = DirectorySlice(subject, revision, "events", r.GetString(5));
                    var visits = DirectorySlice(subject, revision, "visits", r.GetString(6));
                    cards.Add(new
                    {
                        subject, archived = r.GetBoolean(1), revision,
                        canManage = r.GetBoolean(3), blocker = r.IsDBNull(4) ? null : r.GetString(4),
                        events = events.Entries, visits = visits.Entries,
                        earlier = new { events = events.Earlier, visits = visits.Earlier }
                    });
                }
            }
            // The profile lock still excludes both new challenges and verification.
            // Replaying an old command must never invalidate a newer session.
            if (result == "applied") auth.Revoke(cmd.Subject!);
            await CommitWeb(tx,admission,ct);
            if (cmd.Track == true || cmd.CardPartition is not null)
                return Results.Json(new { run, result, cards, cardPartition = partition, cmd.Key, outcome });
            return Results.Json(new { run, result, cards });
        }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure e)
        {
            int status = e.Code switch { "invalid" => 400, "denied" => 403, _ => 409 };
            return Results.Json(new { error = e.Code }, statusCode: status);
        }
        catch (PostgresException e) when (e.SqlState == "42883")
        { return Results.Json(new { error = "upgrade_required" }, statusCode: 409); }
        catch (NpgsqlException) { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
    }
}
