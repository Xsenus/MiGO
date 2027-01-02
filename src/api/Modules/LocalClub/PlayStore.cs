using Npgsql;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PlayRequest(string Actor, Guid? Run, PlayCommand? Command, Guid? From = null,
    bool RequireClient = false, bool RequirePublic = false, PlayCommand? Lookup = null)
{
    internal CalendarMode Mode => new(RequireClient, RequirePublic);

    internal void ValidateLookup(Guid current)
    {
        if (Lookup is null || Command is not null || From is not null || !Mode.ValidFor(Actor))
            throw new ClubFailure("invalid");
        if (Actor == "admin" ? Lookup.Action is not ("create" or "hold" or "cancel" or "invite") : !RequireClient)
            throw new ClubFailure("invalid");
        if (Run != current) throw new ClubFailure("reset");
        Lookup.Validate(Actor);
        if (Lookup.Action == "invite" && Lookup.Nominee is not ("player" or "guest")) throw new ClubFailure("invalid");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PlayCommand(Guid Key, string Action, Guid? Id, int? Revision, string? Date, string? Start,
    int? Court, bool? Coach, PlayTerms? Terms, Guid? Offer, string? Nominee, long? Fee, bool? ShortWindow, string? Provider = null,
    // Preserve the serialized command and replay fingerprint for existing games.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CoachId = null)
{
    internal void Validate(string actor)
    {
        if (Key == Guid.Empty || Provider != null && Fee is not > 0) throw new ClubFailure("invalid");
        if (Action == "create")
        {
            if (actor != "admin") throw new ClubFailure("denied");
            if (Id is not null || Revision is not null || Terms is null || Date is not { Length: 10 } ||
                Start is not { Length: 5 } || Court is not (>= 1 and <= 3) || Coach is null ||
                Offer is not null || Fee is not null || Nominee is not null) throw new ClubFailure("invalid");
            if (CoachId is not null && (Coach != true || CoachId <= 0)) throw new ClubFailure("invalid");
            Terms.Validate();
            return;
        }
        if (Id is null || Id == Guid.Empty || Revision is not > 0 || Date is not null || Start is not null ||
            Court is not null || Coach is not null || CoachId is not null || Terms is not null || ShortWindow is not null ||
            (Action is "accept" or "decline") != Offer.HasValue ||
            (Action is "join" or "accept") != Fee.HasValue ||
            (Action == "invite") != (Nominee is not null)) throw new ClubFailure("invalid");
        if (Action is "hold" or "cancel" or "invite")
        {
            if (actor != "admin") throw new ClubFailure("denied");
        }
        else if (actor == "admin") throw new ClubFailure("denied");
        else if (Action is not ("join" or "leave" or "wait" or "withdraw" or "accept" or "decline"))
            throw new ClubFailure("invalid");
    }
}

// Original training terms only. The live roster and any later refund are separate facts.
internal sealed record SeatCharge(string Currency, long Amount, string Provider)
{
    internal static SeatCharge? Read(PlayCommand cmd, string action, int revision, Guid? seat,
        long? amount, string? provider)
    {
        if (action != cmd.Action || revision != (long)(cmd.Revision ?? 0) + 1)
            throw new ClubFailure("inconsistent");
        if (action is not ("join" or "accept"))
        {
            if (seat is not null || amount is not null || provider is not null) throw new ClubFailure("inconsistent");
            return null;
        }
        if (seat is null || seat == Guid.Empty || amount is null or < 0 or > 100_000_000 || amount != cmd.Fee)
            throw new ClubFailure("inconsistent");
        if (amount == 0)
        {
            if (provider is not null || cmd.Provider is not null) throw new ClubFailure("inconsistent");
            return null;
        }
        // A replay must not consult today's enabled providers. Old clients used only the local simulator.
        if (provider is not ("local" or "yookassa" or "tbank") || provider != (cmd.Provider ?? "local"))
            throw new ClubFailure("inconsistent");
        return new("RUB", amount.Value, provider);
    }
}

internal sealed record GameRow(Guid Id, int Revision, int Court, bool Coach, PlayEvent Game)
{
    internal object Show(string actor, HashSet<Guid> settled, int? assignedCoach, DateTimeOffset now)
    {
        var g = Game;
        var local = ClubRules.Local(g.Starts);
        var offer = g.Queue.Offer;
        var admin = actor == "admin";
        var seats = g.Seats.Where(s => admin || s.Actor == actor).ToArray();
        var requests = seats.Where(s => s.State == "refund_requested").ToArray();
        var refunded = requests.Where(s => settled.Contains(s.Id)).Sum(s => s.Amount);
        return new
        {
            Id, Revision, Court, Coach, coachId = admin ? assignedCoach : null, date = ClubRules.Date(local), start = ClubRules.Time(local),
            g.Terms, g.Count, g.Phase, deadline = ClubRules.Local(g.Cutoff), canHold = admin && g.CanHold(now),
            waiting = g.Queue.Waiting.Contains(actor), waitingCount = g.Queue.Waiting.Count,
            registered = seats.Any(s => s.State == "confirmed" && s.Actor == actor),
            canRejoin = g.Terms.Seats.Rejoin == true || !g.Queue.Closed.Contains(actor),
            reserved = offer is not null, nominees = admin ? g.Queue.Waiting : null,
            offer = offer?.Actor == actor ? new { offer.Id, until = ClubRules.Local(offer.Until) } : null,
            refunds = requests.Sum(s => s.Amount) - refunded, refunded,
            participants = admin ? seats.Where(s => s.State == "confirmed").Select(s => s.Actor).ToArray() : null
        };
    }
}

internal sealed class GameDeadlineBatch
{
    private readonly List<Guid> required = [];
    private readonly List<(Guid Id, DateTimeOffset At)> deferred = [];
    private bool expanded;
    internal bool Pending { get; private set; }
    internal Guid[] Ids => required.ToArray();
    internal bool HasDeferred => deferred.Count != 0;

    internal void Include(Guid id, PlayEvent game, bool changed)
    {
        Pending |= changed;
        if (changed || game.Queue.Offer is not null) required.Add(id);
        else if (game.HasPendingDeadline)
        {
            var next = game.Phase == "open" && game.Cutoff < game.Starts ? game.Cutoff : game.Starts;
            deferred.Add((id, next));
        }
    }

    // At most two expansions even if other deadlines keep arriving. The last
    // pass covers every remaining timer on this page. No mutation has run yet.
    internal bool Expand(DateTimeOffset now)
    {
        if (!deferred.Any(timer => timer.At <= now)) return false;
        foreach (var timer in deferred)
            if (expanded || timer.At <= now) required.Add(timer.Id);
        if (expanded) deferred.Clear();
        else deferred.RemoveAll(timer => timer.At <= now);
        expanded = true;
        return true;
    }
}

internal sealed partial class ClubStore
{
    internal static async Task<IResult> Play(HttpContext http, NpgsqlDataSource service, Guid run, CancellationToken ct)
    {
        bool committed = false;
        try
        {
            var input = await http.Request.ReadFromJsonAsync<PlayRequest>(ct);
            if (input?.Actor is not ("admin" or "player" or "guest")) throw new ClubFailure("denied");
            var mode = input.Mode;
            if (!mode.ValidFor(input.Actor)) throw new ClubFailure("invalid");
            if (input.From == Guid.Empty) throw new ClubFailure("invalid");
            if (input.From is not null && input.Run != run) throw new ClubFailure("reset");
            var actor = input.Actor;
            await using var c = await service.OpenConnectionAsync(ct);
            if (input.Lookup is { } check)
            {
                input.ValidateLookup(run);
                await using var tx = await c.BeginTransactionAsync(ct);
                var (_, admission) = await BindCalendar(tx, actor, mode, http, ct);
                var calendarPartition = QueueAdministrator(actor, admission);
                // Reading the board can advance deadlines. A lookup can only consult the command journal.
                var (confirmed, _, seatCharge) = await PlayReceipt(c, actor, check, ct);
                await CommitWeb(tx, admission, ct);
                if (calendarPartition is not null && check.Action == "invite")
                    return Results.Json(new { run, key = check.Key, lookup = true, confirmed, calendarPartition,
                        invitation = new { queue = "seat", check.Nominee, check.Revision } });
                if (calendarPartition is not null)
                    return Results.Json(new { run, key = check.Key, lookup = true, confirmed, calendarPartition });
                if (seatCharge is not null)
                    return Results.Json(new { run, key = check.Key, lookup = true, confirmed, seatCharge,
                        clientPartition = ClientPartition(admission) });
                return Results.Json(new { run, key = check.Key, lookup = true, confirmed,
                    clientPartition = ClientPartition(admission) });
            }
            Guid? changed = null;
            if (input.Command is { } cmd)
            {
                if (input.Run != run) throw new ClubFailure("reset");
                cmd.Validate(actor);
                await using var tx = await c.BeginTransactionAsync(ct);
                var (options,admission) = await BindCalendar(tx, actor, mode, http, ct);
                changed = await ChangeGame(c, actor, cmd, options, ct);
                await CommitWeb(tx,admission,ct);
                committed = true;
            }
            await using var read = await c.BeginTransactionAsync(ct);
            var (policy,readAccess) = await BindCalendar(read, actor, mode, http, ct);
            var coachAvailable = (await Profiles(c, ct)).Contains("coach");
            async Task Rebind()
            {
                var (_, current) = await BindCalendar(read, actor, mode, http, ct);
                if (current != readAccess) throw new ClubFailure("denied");
            }
            var page = await Board(read, actor, input.From, changed, Rebind, ct);
            await CommitWeb(read,readAccess,ct);
            return Results.Json(new { run, coachAvailable, providers = policy.Providers, changed, key = input.Command?.Key,
                clientPartition = ClientPartition(readAccess), board = page.Items, page.Previous, page.Next, page.From });
        }
        catch (Exception ex) when (committed && (ex is ClubFailure or JsonException or NpgsqlException))
        { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure error) when (error.Code == "inconsistent")
        { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
        catch (ClubFailure error)
        {
            int code = error.Code switch { "denied" => 403, "invalid" => 400, "limit" => 413, _ => 409 };
            return Results.Json(new { error = error.Code }, statusCode: code);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ExclusionViolation)
        { return Results.Json(new { error = "busy" }, statusCode: 409); }
        catch (NpgsqlException) { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
    }

    private static NpgsqlCommand Query(NpgsqlConnection c, string sql, params object[] parameters)
    {
        var command = new NpgsqlCommand(sql, c);
        foreach (object value in parameters) command.Parameters.AddWithValue(value);
        return command;
    }

    private static GameRow ReadGame(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetInt32(1), r.GetInt32(2),
        r.GetBoolean(3), JsonSerializer.Deserialize<PlayEvent>(r.GetString(4)) ?? throw new ClubFailure("invalid"));

    private const int GamePageSize = 100;
    private sealed record GameItem(GameRow Row, HashSet<Guid> Settled, int? CoachId);
    private sealed record GamePage(List<GameItem> Rows, Guid? Previous, Guid? Next);

    private const string GameFields = """
            SELECT id,revision,court,coach,roster,ARRAY(
                SELECT a.seat_id FROM club.game_refund_ack a
                WHERE (a.tenant,a.venue,a.game_id)=(g.tenant,g.venue,g.id)
                  AND g.roster->'Terms' @> jsonb_build_object('Fee',a.amount)
                  AND g.roster->'Seats' @> jsonb_build_array(jsonb_build_object(
                    'Id',a.seat_id,'Actor',a.customer,'Amount',a.amount,'State','refund_requested'))
            ), CASE WHEN club.actor()='admin' AND g.coach THEN (
                SELECT e.coach_id FROM club.entry e
                WHERE (e.tenant,e.venue,e.id)=(g.tenant,g.venue,g.id)
            ) END
            """;

    private static GameItem ReadItem(NpgsqlDataReader reader) =>
        new(ReadGame(reader), reader.GetFieldValue<Guid[]>(5).ToHashSet(),
            reader.IsDBNull(6) ? null : reader.GetInt32(6));

    private static bool Advance(PlayEvent game, DateTimeOffset now)
    {
        var phase = game.Phase;
        var offer = game.Queue.Offer;
        game.Evaluate(now);
        return phase != game.Phase || offer != game.Queue.Offer;
    }

    // From is inclusive. Resolve the game only inside the same authorized list. Time alone
    // cannot identify a boundary when several games start at once on different courts.
    private static async Task<GamePage> GameSlice(NpgsqlConnection c, DateTime first, Guid? from, CancellationToken ct,
        bool locateChange = false)
    {
        var rows = new List<GameItem>();
        Guid? previous = null, next = null;
        // A replay from another page must land on the same boundary as forward
        // navigation. Only this fallback counts earlier keys. Normal requests and
        // worker passes keep the inclusive cursor and never need a total.
        const string cursor = "SELECT starts,id FROM eligible WHERE id=$2";
        const string containingPage = """
            WITH target AS (SELECT starts,id FROM eligible WHERE id=$2)
            SELECT starts,id FROM (
                SELECT starts,id FROM eligible
                WHERE (starts,id) <= (SELECT starts,id FROM target)
                ORDER BY starts DESC,id DESC
                LIMIT (SELECT 1+count(*) % $3 FROM eligible
                       WHERE (starts,id) < (SELECT starts,id FROM target))
            ) prefix ORDER BY starts,id LIMIT 1
            """;
        await using var list = Query(c, $"""
            WITH eligible AS NOT MATERIALIZED (
                SELECT * FROM club.game
                WHERE tenant=1 AND venue=1 AND (starts >= $1 OR roster->>'Phase' IN ('decision','open'))
            ), anchor AS (
                {(locateChange ? containingPage : cursor)}
            )
            {GameFields}, (
                SELECT id FROM (
                    SELECT starts,id FROM eligible
                    WHERE (starts,id) < (SELECT starts,id FROM anchor)
                    ORDER BY starts DESC,id DESC LIMIT $3
                ) earlier ORDER BY starts,id LIMIT 1
            ) AS previous_id FROM eligible g
            WHERE $2 IS NULL OR (starts,id) >= (SELECT starts,id FROM anchor)
            ORDER BY g.starts,g.id LIMIT ($3 + 1)
            """, first);
        list.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid, (object?)from ?? DBNull.Value);
        list.Parameters.AddWithValue(GamePageSize);
        await using var reader = await list.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == GamePageSize) { next = reader.GetGuid(0); break; }
            if (rows.Count == 0 && !reader.IsDBNull(7)) previous = reader.GetGuid(7);
            rows.Add(ReadItem(reader));
        }
        return new(rows, previous, next);
    }

    private static async Task<Dictionary<Guid, GameItem>> LockGameBatch(
        NpgsqlConnection c, Guid[] ids, CancellationToken ct)
    {
        await using (var gate = Query(c, """
            SELECT id FROM club.game WHERE tenant=1 AND venue=1 AND id=ANY($1)
            ORDER BY starts,id FOR UPDATE
            """, ids))
            await gate.ExecuteNonQueryAsync(ct);

        // READ COMMITTED gives this statement a fresh snapshot after all waits.
        // Keep the latest roster, assigned coach and refund evidence together.
        var latest = new Dictionary<Guid, GameItem>();
        await using var refresh = Query(c, GameFields + " FROM club.game g WHERE tenant=1 AND venue=1 AND id=ANY($1)", ids);
        await using var reader = await refresh.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var item = ReadItem(reader);
            latest.Add(item.Row.Id, item);
        }
        if (latest.Count != ids.Length) throw new ClubFailure("denied");
        return latest;
    }

    private static async Task<(object[] Items, Guid? Previous, Guid? Next, Guid? From)> Board(
        NpgsqlTransaction tx, string actor, Guid? from, Guid? changed, Func<Task> rebind, CancellationToken ct)
    {
        var c = tx.Connection!;
        var first = ClubRules.Midnight(await Now(c, ct)).UtcDateTime;
        var page = await GameSlice(c, first, from, ct);
        if (from is not null && page.Rows.Count == 0)
            page = await GameSlice(c, first, null, ct);
        // Keep the command fingerprint independent of navigation. A creation or replay
        // outside the displayed slice must still return its own confirmation.
        if (changed is not null && (page.Next != null || page.Previous != null)
            && !page.Rows.Any(item => item.Row.Id == changed))
        {
            var target = await GameSlice(c, first, changed, ct, locateChange: true);
            if (target.Rows.Count > 0) page = target;
        }
        // A page read may wait past an invitation or registration deadline. The clock used to
        // select the calendar day predates that wait. Sample once for the whole materialized page.
        var now = page.Rows.Count == 0 ? default : await Now(c, ct);
        var batch = new GameDeadlineBatch();
        foreach (var item in page.Rows)
        {
            var game = item.Row.Game;
            bool due = Advance(game, now);
            batch.Include(item.Row.Id, game, due);
        }
        if (batch.Pending)
        {
            // A newly due game may sort before one we already locked. Release
            // this read's locks first, restore the same authorized scope, and
            // acquire the enlarged set in calendar order. Never replay a command.
            const string point = "game_deadlines";
            if (batch.HasDeferred) await tx.SaveAsync(point, ct);
            Dictionary<Guid, GameItem> latest;
            while (true)
            {
                latest = await LockGameBatch(c, batch.Ids, ct);
                now = await Now(c, ct);
                if (!batch.Expand(now)) break;
                await tx.RollbackAsync(point, ct);
                await rebind();
            }
            var changes = new List<GameRow>();
            for (int i = 0; i < page.Rows.Count; i++)
            {
                if (!latest.TryGetValue(page.Rows[i].Row.Id, out var item)) continue;
                if (Advance(item.Row.Game, now))
                {
                    changes.Add(item.Row);
                    item = item with { Row = item.Row with { Revision = checked(item.Row.Revision + 1) } };
                }
                page.Rows[i] = item;
            }
            // Keep the point update for a single transition. Only a group needs array parameters.
            if (changes.Count == 1) await SaveGame(c, changes[0], ct);
            else if (changes.Count > 1) await SaveTransitions(c, changes, ct);
        }
        var board = page.Rows.Select(item => item.Row.Show(actor, item.Settled, item.CoachId, now)).ToArray();
        return (board, page.Previous, page.Next, page.Previous is null ? null : page.Rows[0].Row.Id);
    }

    // Only the already locked games on this page, at most GamePageSize. Keep each expected
    // revision with its own roster. A partial match aborts the enclosing transaction and response.
    private static async Task SaveTransitions(NpgsqlConnection c, List<GameRow> changes, CancellationToken ct)
    {
        await using var write = Query(c, """
            UPDATE club.game AS g SET roster=x.roster::jsonb,revision=g.revision+1
            FROM unnest($1::uuid[],$2::int[],$3::text[]) AS x(id,revision,roster)
            WHERE g.tenant=1 AND g.venue=1 AND g.id=x.id AND g.revision=x.revision
            """, changes.Select(r => r.Id).ToArray(), changes.Select(r => r.Revision).ToArray(),
            changes.Select(r => JsonSerializer.Serialize(r.Game)).ToArray());
        if (await write.ExecuteNonQueryAsync(ct) != changes.Count) throw new ClubFailure("stale");
    }

    private static async Task<GameRow> SaveGame(NpgsqlConnection c, GameRow row, CancellationToken ct)
    {
        await using var write = Query(c, """
            UPDATE club.game SET roster=$1::jsonb,revision=revision+1
            WHERE tenant=1 AND venue=1 AND id=$2 AND revision=$3
            """, JsonSerializer.Serialize(row.Game), row.Id, row.Revision);
        if (await write.ExecuteNonQueryAsync(ct) != 1) throw new ClubFailure("stale");
        return row with { Revision = row.Revision + 1 };
    }

    private static async Task<(Guid? Confirmed, byte[] Fingerprint, SeatCharge? Charge)> PlayReceipt(
        NpgsqlConnection c, string actor, PlayCommand cmd, CancellationToken ct)
    {
        await using (var gate = Query(c, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",
            "play:" + actor + cmd.Key))
            await gate.ExecuteNonQueryAsync(ct);
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd));
        await using (var replay = Query(c, """
            SELECT fingerprint,game_id,action,revision,seat_id,amount,provider FROM club.play_log
            WHERE tenant=1 AND venue=1 AND actor=club.actor() AND staff_id=club.staff_id() AND request_id=$1
            """, cmd.Key))
        await using (var r = await replay.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                if (!fingerprint.AsSpan().SequenceEqual(r.GetFieldValue<byte[]>(0))) throw new ClubFailure("invalid");
                var id = r.GetGuid(1);
                if (cmd.Id is { } expected && id != expected) throw new ClubFailure("invalid");
                var charge = SeatCharge.Read(cmd, r.GetString(2), r.GetInt32(3),
                    r.IsDBNull(4) ? null : r.GetGuid(4), r.IsDBNull(5) ? null : r.GetInt64(5),
                    r.IsDBNull(6) ? null : r.GetString(6));
                return (id, fingerprint, charge);
            }
        }
        return (null, fingerprint, null);
    }

    private static async Task<Guid> ChangeGame(NpgsqlConnection c, string actor, PlayCommand cmd,
        ClubChoices options, CancellationToken ct)
    {
        var (previous, fingerprint, _) = await PlayReceipt(c, actor, cmd, ct);
        if (previous is { } confirmed) return confirmed;
        var provider = cmd.Fee is > 0 ? options.Payment(cmd.Provider) : null;
        var released = new List<Guid>();
        var result = cmd.Action == "create" ? await CreateGame(c, cmd, ct) : await UpdateGame(c, actor, cmd, released, ct);
        Seat? purchased = cmd.Action is "join" or "accept" ? result.Game.Seats[^1] : null;
        await using var log = Query(c, """
            INSERT INTO club.play_log(tenant,venue,actor,request_id,fingerprint,game_id,revision,action,seat_id,amount,released,provider)
            VALUES(1,1,club.actor(),$1,$2,$3,$4,$5,$6,$7,$8,$9)
            """, cmd.Key, fingerprint, result.Id, result.Revision, cmd.Action);
        log.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid, (object?)purchased?.Id ?? DBNull.Value);
        log.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bigint, (object?)purchased?.Amount ?? DBNull.Value);
        log.Parameters.AddWithValue(released.ToArray());
        log.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)provider ?? DBNull.Value);
        await log.ExecuteNonQueryAsync(ct);
        return result.Id;
    }

    private static async Task<GameRow> CreateGame(NpgsqlConnection c, PlayCommand cmd, CancellationToken ct)
    {
        if (cmd.Coach == true) await RequireActive(c, "coach", ct);
        var slot = new ClubCommand(cmd.Key, "book", null, null, cmd.Date, cmd.Start, cmd.Court, cmd.Coach, 0, null);
        await LockResources(c, null, slot, ct);
        var now = await Now(c, ct);
        var start = ClubRules.SlotTime(slot).ToUniversalTime();
        var game = new PlayEvent(cmd.Terms!, start)
        {
            RegistrationLimit = cmd.ShortWindow == true ? now.AddMinutes(1) : null
        };
        if (start >= ClubRules.Midnight(now).AddDays(7) || game.Cutoff <= now || game.Cutoff >= start)
            throw new ClubFailure("stale");
        var row = new GameRow(Guid.NewGuid(), 1, cmd.Court!.Value, cmd.Coach!.Value, game);
        await ClaimOffer(c, start, row.Court, row.Coach, null, ct);
        int? trainer = null;
        if (row.Coach)
        {
            await using var profile = Query(c,"SELECT club.staff_id()>0");
            if (await profile.ExecuteScalarAsync(ct) is true)
                trainer = await TakeCoach(c, cmd.CoachId ?? 0, start, null, ct);
            else if (cmd.CoachId is not null) throw new ClubFailure("invalid");
        }
        await using var create = Query(c, """
            WITH reserved AS (
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version,coach_id)
                VALUES(1,1,$1,'openplay',$2,$3,$4,$5,0,'confirmed','unpaid',1,$7) RETURNING id
            )
            INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
            SELECT 1,1,id,$4,$2,$3,1,$6::jsonb FROM reserved
            """, row.Id, row.Court, row.Coach, start.UtcDateTime, start.AddHours(1).UtcDateTime,
            JsonSerializer.Serialize(game));
        create.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Integer,(object?)trainer ?? DBNull.Value);
        await create.ExecuteNonQueryAsync(ct);
        return row;
    }

    private static async Task<GameRow> UpdateGame(NpgsqlConnection c, string actor, PlayCommand cmd,
        List<Guid> released, CancellationToken ct)
    {
        GameRow row;
        await using (var select = Query(c, """
            SELECT id,revision,court,coach,roster FROM club.game
            WHERE tenant=1 AND venue=1 AND id=$1 FOR UPDATE
            """, cmd.Id!.Value))
        await using (var r = await select.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) throw new ClubFailure("denied");
            row = ReadGame(r);
        }
        if (row.Revision != cmd.Revision) throw new ClubFailure("stale");
        var g = row.Game;
        var active = g.Seats.Where(s => s.State == "confirmed").Select(s => s.Id).ToHashSet();
        var now = await Now(c, ct);
        if (cmd.Action is "hold" or "cancel")
        {
            g.Decide(cmd.Action == "hold", now);
            if (g.Phase == "cancelled")
            {
                var old = new ClubEntry(row.Id, 0, "openplay", g.Starts, row.Court, row.Coach, 0, "confirmed", "unpaid", 1);
                await LockResources(c, old, new(cmd.Key, "cancel", row.Id, 1, null, null, null, null, null, null), ct);
                await using var cancel = Query(c, """
                    UPDATE club.entry SET status='cancelled',version=version+1
                    WHERE tenant=1 AND venue=1 AND id=$1 AND status='confirmed' AND customer='openplay'
                    """, row.Id);
                if (await cancel.ExecuteNonQueryAsync(ct) != 1) throw new ClubFailure("stale");
            }
        }
        else if (cmd.Action == "invite")
        {
            g.Evaluate(now);
            if (!g.Available || g.Phase is not ("open" or "running")) throw new ClubFailure("stale");
            g.Queue.Issue(g.Terms.Seats, now, g.Phase == "open" ? g.Cutoff : g.Starts, cmd.Nominee);
        }
        else g.Participate(actor, cmd.Action, cmd.Offer, cmd.Fee, now);
        foreach (var seat in g.Seats.Where(s => active.Contains(s.Id) && s.State != "confirmed"))
        {
            released.Add(seat.Id);
            if (seat.State != "refund_requested") continue;
            await using var request = Query(c, """
                INSERT INTO club.game_refund(tenant,venue,game_id,seat_id,customer,amount,release_revision)
                VALUES(1,1,$1,$2,$3,$4,$5)
                """, row.Id, seat.Id, seat.Actor, seat.Amount, checked(row.Revision + 1));
            await request.ExecuteNonQueryAsync(ct);
        }
        return await SaveGame(c, row, ct);
    }
}
