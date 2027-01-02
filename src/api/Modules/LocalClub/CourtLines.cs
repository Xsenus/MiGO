using Npgsql;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LineRequest(string Actor, Guid? Run, LineCommand? Command,
    bool RequireClient = false, bool RequirePublic = false, LineCommand? Lookup = null)
{
    internal CalendarMode Mode => new(RequireClient, RequirePublic);

    internal void ValidateLookup(Guid current)
    {
        if (Lookup is null || Command is not null || !Mode.ValidFor(Actor) ||
            (Actor == "admin" ? Lookup.Action is not ("create" or "invite") : !RequireClient))
            throw new ClubFailure("invalid");
        if (Run != current) throw new ClubFailure("reset");
        Lookup.Validate(Actor);
        if (Lookup.Action == "invite" && Lookup.Nominee is not ("player" or "guest")) throw new ClubFailure("invalid");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LineCommand(Guid Key, string Action, Guid? Id, int? Revision, string? Date, string? Start,
    int? Court, bool? Coach, OfferPolicy? Policy, Guid? Offer, string? Nominee)
{
    internal void Validate(string actor)
    {
        if (Key == Guid.Empty || Action is not ("create" or "invite" or "wait" or "withdraw" or "decline"))
            throw new ClubFailure("invalid");
        if ((Action is "create" or "invite") != (actor == "admin")) throw new ClubFailure("denied");
        if (Action == "create")
        {
            if (Id is not null || Revision is not null || Date is not { Length: 10 } || Start is not { Length: 5 } ||
                Court is not (>= 1 and <= 3) || Coach is null || Policy is null || Offer is not null || Nominee is not null)
                throw new ClubFailure("invalid");
            Policy.Validate();
        }
        else if (Id is null || Id == Guid.Empty || Revision is not > 0 || Date is not null || Start is not null ||
            Court is not null || Coach is not null || Policy is not null || (Action == "decline") != Offer.HasValue ||
            (Action == "invite") != (Nominee is not null)) throw new ClubFailure("invalid");
    }
}

internal sealed record CourtLine(Guid Id, int Revision, DateTimeOffset Starts, int Court, bool Coach,
    OfferPolicy Policy, WaitingList Queue)
{
    internal int[] Keys() => ClubStore.SlotKeys(Starts, Court, Coach);

    // Both policies expire invitations. Only FIFO can issue one without an administrator.
    internal bool NeedsDeadlineCheck => Queue.Offer is not null ||
        (Policy.Order == "fifo" && Queue.Waiting.Count != 0);

    // A coached booking covers the plain court too. A lesson elsewhere cannot upgrade it.
    internal bool BookedBy(IReadOnlyDictionary<(DateTimeOffset Starts, int Court), bool> bookings) =>
        bookings.TryGetValue((Starts, Court), out var coached) && (!Coach || coached);

    internal object Show(string actor, bool free, bool booked, TariffSheet sheet)
    {
        var local = ClubRules.Local(Starts);
        var rates = sheet.Quote(local, Court);
        var offer = Queue.Offer;
        var admin = actor == "admin";
        return new
        {
            Id, Revision, Court, Coach, date = ClubRules.Date(local), start = ClubRules.Time(local), Policy,
            courtPrice = rates.Court, price = rates.Court + (Coach ? rates.Coach : 0),
            waitingCount = Queue.Waiting.Count, waiting = Queue.Waiting.Contains(actor),
            canRejoin = Policy.Rejoin == true || !Queue.Closed.Contains(actor), free, booked,
            reserved = offer is not null, nominees = admin ? Queue.Waiting : null,
            offer = offer?.Actor == actor ? new { offer.Id, until = ClubRules.Local(offer.Until) } : null
        };
    }
}

// Each line covers one hour. Plain and coached versions of the same court
// must stay together, as must all bundles competing for the hour's coach.
internal sealed record CourtDeadlineGroup(int Gate, int[] Courts, Guid[] Ids)
{
    internal static CourtDeadlineGroup[] Plan(IEnumerable<CourtLine> targets) =>
        targets.GroupBy(t => (t.Starts, t.Court))
            .Select(g => (Keys: ClubStore.SlotKeys(g.Key.Starts, g.Key.Court, g.Any(t => t.Coach)),
                Ids: g.Select(t => t.Id)))
            .GroupBy(t => t.Keys[0]) // coach hour first when present, otherwise the court itself
            .Select(g => new CourtDeadlineGroup(g.Key, g.Select(t => t.Keys[^1]).ToArray(),
                g.SelectMany(t => t.Ids).ToArray())).ToArray();

    internal static void KeepComplete(IEnumerable<CourtDeadlineGroup> groups, List<CourtLine> rows)
    {
        var locked = rows.Select(r => r.Id).ToHashSet();
        var available = groups.Where(g => g.Ids.All(locked.Contains)).SelectMany(g => g.Ids).ToHashSet();
        rows.RemoveAll(r => !available.Contains(r.Id));
    }
}

internal sealed partial class ClubStore
{
    internal static async Task<IResult> Lines(HttpContext http, NpgsqlDataSource service, Guid run, CancellationToken ct)
    {
        bool committed = false;
        try
        {
            var input = await http.Request.ReadFromJsonAsync<LineRequest>(ct);
            if (input?.Actor is not ("admin" or "player" or "guest")) throw new ClubFailure("denied");
            var mode = input.Mode;
            if (!mode.ValidFor(input.Actor)) throw new ClubFailure("invalid");
            var actor = input.Actor;
            await using var c = await service.OpenConnectionAsync(ct);
            if (input.Lookup is { } check)
            {
                input.ValidateLookup(run);
                await using var tx = await c.BeginTransactionAsync(ct);
                var (_, admission) = await BindCalendar(tx, actor, mode, http, ct);
                var calendarPartition = QueueAdministrator(actor, admission);
                // Reading the board can advance deadlines. A lookup can only consult the command journal.
                var (confirmed, _) = await LineReceipt(c, actor, check, ct);
                await CommitWeb(tx, admission, ct);
                if (calendarPartition is not null && check.Action == "create")
                    return Results.Json(new { run, key = check.Key, lookup = true, confirmed, calendarPartition, queue = "court" });
                if (calendarPartition is not null)
                    return Results.Json(new { run, key = check.Key, lookup = true, confirmed, calendarPartition,
                        invitation = new { queue = "court", check.Nominee, check.Revision } });
                return Results.Json(new { run, key = check.Key, lookup = true, confirmed,
                    clientPartition = ClientPartition(admission) });
            }
            Guid? changed = null;
            if (input.Command is { } cmd)
            {
                if (input.Run != run) throw new ClubFailure("reset");
                cmd.Validate(actor);
                await using var tx = await c.BeginTransactionAsync(ct);
                var (_,admission) = await BindCalendar(tx, actor, mode, http, ct);
                changed = await ChangeLine(c, actor, cmd, ct);
                await CommitWeb(tx,admission,ct);
                committed = true;
            }
            await using var read = await c.BeginTransactionAsync(ct);
            var (_,readAccess) = await BindCalendar(read, actor, mode, http, ct);
            var coachAvailable = (await Profiles(c, ct)).Contains("coach");
            var board = await LineBoard(c, actor, coachAvailable, deadlinesOnly: false, ct);
            await CommitWeb(read,readAccess,ct);
            return Results.Json(new { run, coachAvailable, changed, key = input.Command?.Key,
                clientPartition = ClientPartition(readAccess), board });
        }
        catch (Exception ex) when (committed && (ex is ClubFailure or JsonException or NpgsqlException))
        { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure error)
        {
            int code = error.Code switch { "denied" => 403, "invalid" => 400, _ => 409 };
            return Results.Json(new { error = error.Code }, statusCode: code);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        { return Results.Json(new { error = "busy" }, statusCode: 409); }
        catch (NpgsqlException) { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
    }

    private enum LineLock { Read, Wait, SkipBusy }

    private static async Task<List<CourtLine>> LoadLines(NpgsqlConnection c, Guid[]? ids, CancellationToken ct,
        LineLock mode = LineLock.Wait)
    {
        const string select = """
            SELECT id,revision,starts,court,coach,policy,waiting FROM club.court_line
            WHERE tenant=1 AND venue=1 AND starts > statement_timestamp()
            """;
        const string order = " ORDER BY starts,court,coach";
        string suffix = mode switch
        {
            LineLock.Read => "",
            LineLock.SkipBusy => " FOR UPDATE SKIP LOCKED",
            _ => " FOR UPDATE"
        };
        await using var q = ids is null ? Query(c, select + order) :
            Query(c, select + " AND id=ANY($1)" + order + suffix, ids);
        var rows = new List<CourtLine>();
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new(r.GetGuid(0), r.GetInt32(1), new(r.GetDateTime(2)), r.GetInt32(3), r.GetBoolean(4),
                JsonSerializer.Deserialize<OfferPolicy>(r.GetString(5)) ?? throw new ClubFailure("invalid"),
                JsonSerializer.Deserialize<WaitingList>(r.GetString(6)) ?? throw new ClubFailure("invalid")));
        return rows;
    }

    private sealed record Occupancy(int[] Keys, DateTimeOffset? Expires);

    // club.occupied emits (hour,0,true) when no trainer remains on shift.
    // Multi-day ranges also contain overnight markers. Neither is a court claim.
    internal static int[] OccupancyKeys(DateTimeOffset hour, int court, bool coached) =>
        court == 0 && coached ? [CoachHourKey(hour)] : SlotKeys(hour, court, coached);

    private static async Task<List<Occupancy>> ReadOccupancy(NpgsqlConnection c, DateTimeOffset from,
        DateTimeOffset until, CancellationToken ct)
    {
        // occupied() includes invitations active at statement start. Tag those with their
        // deadlines in the same snapshot. EXCEPT ALL preserves any matching booking.
        await using var q = Query(c, """
            WITH offers AS MATERIALIZED (
                SELECT starts,court,coach,expires FROM club.court_line
                WHERE tenant=1 AND venue=1 AND starts >= $1 AND starts < $2 AND expires > statement_timestamp()
            )
            SELECT slot,court_no,coached,NULL::timestamptz FROM (
                SELECT slot,court_no,coached FROM club.occupied(1,1,$1,$2)
                EXCEPT ALL SELECT starts,court,coach FROM offers
            ) fixed
            UNION ALL SELECT starts,court,coach,expires FROM offers
            """, from.UtcDateTime, until.UtcDateTime);
        var rows = new List<Occupancy>();
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new(OccupancyKeys(new(r.GetDateTime(0)), r.GetInt32(1), r.GetBoolean(2)),
                r.IsDBNull(3) ? null : new DateTimeOffset(r.GetDateTime(3))));
        return rows;
    }

    private static HashSet<int> TakenKeys(List<Occupancy> rows, DateTimeOffset now) =>
        rows.Where(r => r.Expires is null || r.Expires > now).SelectMany(r => r.Keys).ToHashSet();

    // Resource lock keys deliberately share one coaching flag per hour. Ownership instead
    // comes from one confirmed reservation of this profile on this court and at this time.
    private static async Task<Dictionary<(DateTimeOffset Starts, int Court), bool>> OwnBookings(
        NpgsqlConnection c, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var bookings = new Dictionary<(DateTimeOffset, int), bool>();
        await using var q = Query(c, "SELECT slot,court_no,coached FROM club.mine($1,$2)",
            from.UtcDateTime, until.UtcDateTime);
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            bookings.Add((new DateTimeOffset(r.GetDateTime(0)), r.GetInt32(1)), r.GetBoolean(2));
        return bookings;
    }

    private static async Task<List<CourtLine>> TryLockDeadlines(NpgsqlConnection c, List<CourtLine> targets,
        CancellationToken ct)
    {
        var groups = CourtDeadlineGroup.Plan(targets);
        // A worker tries the common key before any dependent court so two
        // workers cannot split a bundle. All locks live only for this transaction.
        await using var q = Query(c, """
            SELECT gate, bool_and(CASE
                WHEN NOT pg_try_advisory_xact_lock(hashtext($3),gate) THEN false
                WHEN gate=resource THEN true
                ELSE pg_try_advisory_xact_lock(hashtext($3),resource) END)
            FROM unnest($1::int[], $2::int[]) AS claims(gate,resource)
            GROUP BY gate
            """, groups.SelectMany(g => g.Courts.Select(_ => g.Gate)).ToArray(),
            groups.SelectMany(g => g.Courts).ToArray(), ResourceScope(ClubSite.Home));
        var acquired = new HashSet<int>();
        await using (var result = await q.ExecuteReaderAsync(ct))
            while (await result.ReadAsync(ct))
                if (result.GetBoolean(1)) acquired.Add(result.GetInt32(0));
        if (acquired.Count == 0) return [];
        var eligible = groups.Where(g => acquired.Contains(g.Gate)).ToArray();
        var ids = eligible.SelectMany(g => g.Ids).ToArray();
        var rows = await LoadLines(c, ids, ct, LineLock.SkipBusy);
        // A row lock or an elapsed start can also remove one of the candidates.
        // Never let a later queue take a resource from a skipped one.
        if (rows.Count != ids.Length) CourtDeadlineGroup.KeepComplete(eligible, rows);
        return rows;
    }

    private static async Task<object[]> LineBoard(NpgsqlConnection c, string actor, bool coachAvailable,
        bool deadlinesOnly, CancellationToken ct)
    {
        // At most 7 days x 12 hours x 3 courts x 2 bundles in the local fixture.
        var targets = await LoadLines(c, null, ct);
        if (!coachAvailable) targets.RemoveAll(t => t.Coach);
        // The worker can skip idle rows before taking any resource locks. If a
        // command adds work later, its board read or the next tick will see it.
        // Keep every invitation, including those that may expire during the wait.
        if (deadlinesOnly) targets.RemoveAll(t => !t.NeedsDeadlineCheck);
        if (targets.Count == 0) return [];
        List<CourtLine> rows;
        if (deadlinesOnly) rows = await TryLockDeadlines(c, targets, ct);
        else
        {
            // Interactive reads still wait for every resource and return the full board.
            await LockKeys(c, targets.SelectMany(t => t.Keys()).Distinct().ToArray(), ct);
            rows = await LoadLines(c, targets.Select(t => t.Id).ToArray(), ct);
        }
        if (rows.Count == 0) return [];
        var from = rows[0].Starts;
        var until = rows[^1].Starts.AddHours(1);
        var occupancy = await ReadOccupancy(c, from, until, ct);
        var own = await OwnBookings(c, from, until, ct);
        var sheet = await Prices(c, ClubSite.Home, ct);
        var now = await Now(c, ct);
        var busy = TakenKeys(occupancy, now);
        var current = new List<CourtLine>();
        foreach (var row in rows.Where(l => l.Starts > now))
        {
            var offer = row.Queue.Offer;
            row.Queue.Expire(now);
            if (row.Policy.Order == "fifo" && row.Queue.Waiting.Count > 0 &&
                row.Queue.Offer is null && !busy.Overlaps(row.Keys()))
            {
                row.Queue.Issue(row.Policy, now, row.Starts);
                busy.UnionWith(row.Keys());
            }
            current.Add(offer == row.Queue.Offer ? row : await SaveLine(c, row, ct));
        }
        return current.Select(l => l.Show(actor, !busy.Overlaps(l.Keys()), l.BookedBy(own), sheet)).ToArray();
    }

    private static async Task<CourtLine> SaveLine(NpgsqlConnection c, CourtLine row, CancellationToken ct)
    {
        await using var save = Query(c, """
            UPDATE club.court_line SET waiting=$1::jsonb,revision=revision+1,
                offer_id=($1::jsonb->'Offer'->>'Id')::uuid, offered_to=$1::jsonb->'Offer'->>'Actor',
                expires=($1::jsonb->'Offer'->>'Until')::timestamptz
            WHERE tenant=1 AND venue=1 AND id=$2 AND revision=$3
            """, JsonSerializer.Serialize(row.Queue), row.Id, row.Revision);
        if (await save.ExecuteNonQueryAsync(ct) != 1) throw new ClubFailure("stale");
        return row with { Revision = row.Revision + 1 };
    }

    private static async Task<(Guid? Confirmed, byte[] Fingerprint)> LineReceipt(NpgsqlConnection c, string actor, LineCommand cmd, CancellationToken ct)
    {
        await using (var gate = Query(c, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",
            "line:" + actor + cmd.Key))
            await gate.ExecuteNonQueryAsync(ct);
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd));
        await using (var replay = Query(c, """
            SELECT fingerprint,line_id FROM club.line_log
            WHERE tenant=1 AND venue=1 AND actor=club.actor() AND staff_id=club.staff_id() AND request_id=$1
            """, cmd.Key))
        await using (var r = await replay.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                if (!fingerprint.AsSpan().SequenceEqual(r.GetFieldValue<byte[]>(0))) throw new ClubFailure("invalid");
                var id = r.GetGuid(1);
                if (cmd.Id is { } expected && id != expected) throw new ClubFailure("invalid");
                return (id, fingerprint);
            }
        }
        return (null, fingerprint);
    }

    private static async Task<Guid> ChangeLine(NpgsqlConnection c, string actor, LineCommand cmd, CancellationToken ct)
    {
        var (previous, fingerprint) = await LineReceipt(c, actor, cmd, ct);
        if (previous is { } confirmed) return confirmed;

        CourtLine target;
        if (cmd.Action == "create")
        {
            var slot = new ClubCommand(cmd.Key, "book", null, null, cmd.Date, cmd.Start, cmd.Court, cmd.Coach, 0, null);
            target = new(Guid.NewGuid(), 1, ClubRules.SlotTime(slot).ToUniversalTime(), cmd.Court!.Value,
                cmd.Coach!.Value, cmd.Policy!, new());
        }
        else
            target = (await LoadLines(c, [cmd.Id!.Value], ct, LineLock.Read)).SingleOrDefault()
                ?? throw new ClubFailure("stale");

        if (target.Coach) await RequireActive(c, "coach", ct);
        await LockKeys(c, target.Keys(), ct);
        if (cmd.Id is not null)
        {
            target = (await LoadLines(c, [target.Id], ct)).SingleOrDefault() ?? throw new ClubFailure("stale");
            if (target.Revision != cmd.Revision) throw new ClubFailure("stale");
        }
        var ownBooking = cmd.Action == "wait" &&
            target.BookedBy(await OwnBookings(c, target.Starts, target.Starts.AddHours(1), ct));
        var occupancy = await ReadOccupancy(c, target.Starts, target.Starts.AddHours(1), ct);
        var now = await Now(c, ct);
        if (target.Starts <= now || target.Starts >= ClubRules.Midnight(now).AddDays(7)) throw new ClubFailure("stale");
        var busy = TakenKeys(occupancy, now).Overlaps(target.Keys());
        if (cmd.Action == "create")
        {
            if (!busy) throw new ClubFailure("stale");
            await using var create = Query(c, """
                INSERT INTO club.court_line(tenant,venue,id,starts,court,coach,policy,waiting,revision)
                VALUES(1,1,$1,$2,$3,$4,$5::jsonb,$6::jsonb,1)
                """, target.Id, target.Starts.UtcDateTime, target.Court, target.Coach,
                JsonSerializer.Serialize(target.Policy), JsonSerializer.Serialize(target.Queue));
            await create.ExecuteNonQueryAsync(ct);
        }
        else
        {
            var queue = target.Queue;
            queue.Expire(now);
            switch (cmd.Action)
            {
                case "wait":
                    if (ownBooking || (!busy && queue.Waiting.Count == 0)) throw new ClubFailure("stale");
                    queue.Enqueue(target.Policy, actor);
                    break;
                case "withdraw": queue.Withdraw(actor); break;
                case "decline": queue.Answer(actor, cmd.Offer, now, false); break;
                case "invite":
                    if (busy) throw new ClubFailure("busy");
                    await ClaimOffer(c, target.Starts, target.Court, target.Coach, null, ct);
                    queue.Issue(target.Policy, await Now(c, ct), target.Starts, cmd.Nominee);
                    break;
                default: throw new ClubFailure("invalid");
            }
            await SaveLine(c, target, ct);
        }
        await using var log = Query(c, """
            INSERT INTO club.line_log(tenant,venue,actor,request_id,fingerprint,line_id)
            VALUES(1,1,club.actor(),$1,$2,$3)
            """, cmd.Key, fingerprint, target.Id);
        await log.ExecuteNonQueryAsync(ct);
        return target.Id;
    }
}
