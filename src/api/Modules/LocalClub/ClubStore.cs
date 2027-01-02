using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed record ClubResult(Guid Id, string Number, int Version)
{
    internal ClubAmounts? ReceiptPrice { get; init; }
}

// A server-side assignment, never bound from a request DTO. The interactive pilot
// still uses one fixed site. Tests exercise further assignments on the same connection.
internal readonly record struct ClubSite(int Tenant, int Venue)
{
    internal static readonly ClubSite Home = new(1,1);
    internal string Lock(string resource) =>
        FormattableString.Invariant($"club:{resource}:{Tenant}:{Venue}");
}

internal sealed partial class ClubStore(NpgsqlDataSource data)
{
    private static Task Bind(NpgsqlConnection c, string actor, CancellationToken ct) =>
        Bind(c,ClubSite.Home,actor,ct);

    private static async Task Bind(NpgsqlConnection c, ClubSite site, string actor, CancellationToken ct)
    {
        await using var scope = Query(c,"""
            SELECT set_config('club.tenant',$1::int::text,true), set_config('club.venue',$2::int::text,true),
                   set_config('club.actor',$3,true), set_config('lock_timeout','2500ms',true)
            """,site.Tenant,site.Venue,actor);
        await scope.ExecuteNonQueryAsync(ct);
        await using var access = new NpgsqlCommand("SELECT club.authorize()", c);
        if (await access.ExecuteScalarAsync(ct) is not true) throw new ClubFailure("denied");
    }

    private static async Task<DateTimeOffset> Now(NpgsqlConnection c, CancellationToken ct)
    {
        await using var time = new NpgsqlCommand("SELECT clock_timestamp()",c);
        return new((DateTime)(await time.ExecuteScalarAsync(ct))!);
    }

    private const string Fields = "id,number,customer,starts,court,coach,price,status,payment,version,coach_id";
    private static ClubEntry Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetInt64(1), r.GetString(2),
        new DateTimeOffset(r.GetDateTime(3)), r.GetInt32(4), r.GetBoolean(5), r.GetInt64(6),
        r.GetString(7), r.GetString(8), r.GetInt32(9), r.IsDBNull(10) ? null : r.GetInt32(10));

    // A public tab namespace, derived only from the verified D2 binding. Demo profiles have none.
    private static Guid? ClientPartition(VenueAccess? admission) =>
        admission is { Staff: false } ? CalendarPartition.For(admission.Scope) : null;

    // Never consult a shared demo administrator journal, even for an empty lookup.
    private static Guid? QueueAdministrator(string actor, VenueAccess? admission)
    {
        if (actor != "admin") return null;
        if (admission is not { Staff: true }) throw new ClubFailure("denied");
        return CalendarPartition.For(admission.Scope);
    }

    private static async Task<(ClubChoices, VenueAccess?)> BindCalendar(
        NpgsqlTransaction tx, string actor, CalendarMode mode, HttpContext http, CancellationToken ct)
    {
        var (options, admission) = await BindProfile(tx, actor, http, ct);
        mode.Check(actor, admission is { Staff: false } ? admission.Scope : null);
        return (options, admission);
    }

    internal async Task<object> Calendar(HttpContext http, string actor, CancellationToken ct, CalendarMode mode = default)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var (options,admission) = await BindCalendar(tx, actor, mode, http, ct);
        var now = await Now(c, ct);
        var first = ClubRules.Midnight(now);
        var last = first.AddDays(7);
        var entries = new List<object>();
        await using (var bookings = new NpgsqlCommand("""
            SELECT e.id,e.number,e.customer,e.starts,e.court,e.coach,e.price,e.status,
                CASE WHEN e.payment='requested' AND e.status='cancelled' AND a.version=e.version
                    AND a.customer=e.customer AND a.amount=e.price AND a.currency='RUB' AND a.provider=e.provider
                    THEN 'refunded' ELSE e.payment END,e.version,e.coach_id,e.provider
            FROM club.entry e LEFT JOIN club.refund_ack a
              ON (a.tenant,a.venue,a.entry_id)=(e.tenant,e.venue,e.id)
            WHERE e.tenant=1 AND e.venue=1 AND e.starts >= $1 AND e.starts < $2
            ORDER BY e.starts,e.id
            """,c))
        {
            bookings.Parameters.AddWithValue(first.UtcDateTime);
            bookings.Parameters.AddWithValue(last.UtcDateTime);
            await using var reader = await bookings.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) entries.Add(Read(reader).Show(actor, now, reader.IsDBNull(11) ? null : reader.GetString(11)));
        }
        var notices = new List<object>();
        await using (var inbox = Query(c, """
            SELECT i.kind,i.starts,i.court,i.created,(
              -- Validate the stored positions before omitting skips. Otherwise
              -- a lone fallback looks like a successful first attempt.
              SELECT CASE WHEN bool_or(d.attempt=2) AND
                               NOT bool_or(d.attempt=1 AND coalesce(d.resolution,d.outcome)='failed')
                     THEN 'null'::jsonb
                     ELSE coalesce(jsonb_agg(jsonb_build_object('channel',d.channel,'outcome',coalesce(d.resolution,d.outcome))
                                             ORDER BY d.attempt) FILTER (WHERE d.channel<>'none'),'[]'::jsonb) END
              FROM club.delivery d WHERE (d.tenant,d.venue,d.event_id)=(i.tenant,i.venue,i.id)
            ) FROM club.inbox i
            WHERE tenant=1 AND venue=1 AND recipient=club.actor()
              AND (expires IS NULL OR expires>statement_timestamp())
            ORDER BY created DESC,id LIMIT 12
            """))
        await using (var reader = await inbox.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var local = ClubRules.Local(new(reader.GetDateTime(1)));
                notices.Add(new { kind = reader.GetString(0), date = ClubRules.Date(local),
                    start = ClubRules.Time(local), court = reader.GetInt32(2),
                    created = ClubRules.Local(new(reader.GetDateTime(3))),
                    deliveries = JsonSerializer.Deserialize<JsonElement>(reader.GetString(4)) });
            }
        var profiles = await Profiles(c, ct);
        bool personal = http.RequestServices.GetRequiredService<ClubStaff>().Enabled;
        var lessons = await LoadLessons(c,now,personal,profiles.Contains("coach"),ct);
        var coaches = lessons.Coaches;
        var coachAvailable = lessons.CoachAvailable;
        var sheet = await Prices(c,ClubSite.Home,ct);
        var players = actor == "admin" ? profiles.Where(p => p != "coach").ToArray() : null;
        await CommitWeb(tx,admission,ct);

        // Repeatable Read can predate a wait on the options lock. Unlike a D2
        // session, an unsigned profile has no device row locked against revocation.
        // Keep the calendar snapshot intact, but only release it under current policy.
        if (admission is null && actor is "player" or "guest")
        {
            await using var check = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await Bind(c,actor,ct);
            var current = await Policy(c,ClubSite.Home,false,ct);
            if (current.Choices.RequireCode) throw new ClubFailure("denied");
            await check.CommitAsync(ct);
        }

        var days = new List<string>(7);
        var slots = new List<object>(252);
        for (int d = 0; d < 7; d++)
        {
            var day = first.AddDays(d);
            var date = ClubRules.Date(day);
            days.Add(date);
            if (personal && actor == "coach") continue;
            for (int h = 9; h < 21; h++)
            {
                var start = day.AddHours(h);
                var lesson = lessons.Read(start,60);
                for (int court = 1; court <= 3; court++)
                {
                    var (price,supplement) = sheet.Quote(start,court);
                    slots.Add(new
                    {
                        date, start = ClubRules.Time(start), court, available = lesson.Available(court),
                        price, elapsed = lesson.Elapsed, availableCoaches = lesson.AvailableCoaches,
                        withCoach = lesson.WithCoach(court),
                        coachedPrice = price + supplement
                    });
                }
            }
        }
        var clientPartition = ClientPartition(admission);
        return new { providers = options.Providers, players, coachAvailable, coaches, days, slots, bookings = entries,
            notices, coachName = personal ? "Тренер клуба" : "Алексей", zone = ClubRules.Zone, clientPartition };
    }

    private static int CoachHourKey(DateTimeOffset hour) =>
        checked((int)(hour.ToUnixTimeSeconds() / 3600 * 4));

    // Queue and game locks share one hour gate for all trainers (0) and separate courts 1..3.
    // Include both ends of a move, even when only the court changes.
    internal static int[] SlotKeys(DateTimeOffset starts, int court, bool coach, int minutes = 60)
    {
        if (court is < 1 or > 3) throw new ClubFailure("invalid");
        var hours = LessonHours(starts, minutes);
        var keys = new int[hours.Length * (coach ? 2 : 1)];
        int index = 0;
        foreach (var time in hours)
        {
            int hour = CoachHourKey(time);
            if (coach) keys[index++] = hour;
            keys[index++] = hour + court;
        }
        return keys;
    }

    internal static int[] ResourceKeys(ClubEntry? old, ClubCommand cmd)
    {
        var keys = new SortedSet<int>();
        if (old is not null) keys.UnionWith(SlotKeys(old.Starts, old.Court, old.Coach));
        if (cmd.Action is "book" or "repair" or "move")
            keys.UnionWith(SlotKeys(ClubRules.SlotTime(cmd), cmd.Court!.Value, cmd.Coach == true));
        return keys.ToArray();
    }

    internal static async Task LockResources(NpgsqlConnection c, ClubEntry? old, ClubCommand cmd, CancellationToken ct)
        => await LockKeys(c, ResourceKeys(old, cmd), ct);

    private static Task LockKeys(NpgsqlConnection c, int[] keys, CancellationToken ct)
        => LockKeys(c, ClubSite.Home, keys, ct);

    private static string ResourceScope(ClubSite site) => FormattableString.Invariant($"club:{site.Tenant}:{site.Venue}");

    private static async Task LockKeys(NpgsqlConnection c, ClubSite site, int[] keys, CancellationToken ct)
    {
        await using var resources = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(hashtext($2), resource)
            FROM unnest($1::integer[]) AS claims(resource) ORDER BY resource
            """, c);
        resources.Parameters.AddWithValue(keys);
        resources.Parameters.AddWithValue(ResourceScope(site));
        await resources.ExecuteNonQueryAsync(ct);
    }

    private static async Task ClaimOffer(NpgsqlConnection c, DateTimeOffset starts, int court, bool coach,
        Guid? invitation, CancellationToken ct)
    {
        await using var q = Query(c, "SELECT club.claim_offer($1,$2,$3,$4)", starts.UtcDateTime, court, coach);
        q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid, (object?)invitation ?? DBNull.Value);
        if (await q.ExecuteScalarAsync(ct) is not true)
            throw new ClubFailure(invitation is null ? "busy" : "stale");
    }

    internal async Task<ClubResult?> Execute(HttpContext http, string actor, ClubCommand cmd, bool lookupOnly,
        CancellationToken ct, CalendarMode mode = default)
    {
        if (actor == "coach" || actor != "admin" && (cmd.Action is "repair" or "attend" || cmd.Customer != null)
            || actor == "admin" && cmd.Action == "pay") throw new ClubFailure("denied");
        if (!cmd.ValidFor(actor)) throw new ClubFailure("invalid");
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        // Check the mode before request replay, lookup or any change, even if a tab missed a login event.
        var (options,admission) = await BindCalendar(tx, actor, mode, http, ct);
        // Same intent cannot run concurrently. A lock hash collision only serializes unrelated requests.
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1,0))", c))
        {
            gate.Parameters.AddWithValue(actor + cmd.Key);
            await gate.ExecuteNonQueryAsync(ct);
        }
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd));
        ClubResult? prior = null;
        await using (var replay = new NpgsqlCommand("""
            SELECT fingerprint,entry_id,(snapshot->>'number')::bigint,version,snapshot->'pricing',tariff_revision,
                action=$2 AND snapshot @> jsonb_build_object('tenant',tenant,'venue',venue,'id',entry_id,
                    'version',version,'currency','RUB','status','confirmed') AND
                snapshot->'price'=snapshot#>'{pricing,amounts,total}' AND
                snapshot->'coach'=to_jsonb((snapshot#>'{pricing,amounts,coach}')<>'null'::jsonb)
            FROM club.receipt WHERE tenant=1 AND venue=1 AND actor=club.actor() AND staff_id=club.staff_id() AND request_id=$1
            """, c))
        {
            replay.Parameters.AddWithValue(cmd.Key);
            replay.Parameters.AddWithValue(cmd.Action);
            await using var r = await replay.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                if (!fingerprint.AsSpan().SequenceEqual(r.GetFieldValue<byte[]>(0))) throw new ClubFailure("invalid");
                var entryId = r.GetGuid(1);
                var version = r.GetInt32(3);
                prior = new(entryId, ClubEntry.Reference(r.GetInt64(2)), version)
                {
                    ReceiptPrice = ClubReceiptPrice.Read(r.IsDBNull(4) ? null : r.GetString(4), ClubSite.Home,
                        cmd, entryId, version, r.IsDBNull(5) ? null : r.GetInt32(5), !r.IsDBNull(6) && r.GetBoolean(6))
                };
            }
        }
        // A lookup takes the same authorization and request locks as a replay, but never starts a write.
        // A missing receipt is inconclusive: the original request may still be in transit.
        if (prior is not null || lookupOnly)
        {
            await CommitWeb(tx,admission,ct);
            return prior;
        }
        var provider = cmd.Action == "pay" ? options.Payment(cmd.Provider) : null;
        ClubEntry? old = null;
        if (cmd.Id is Guid id)
        {
            await using var current = new NpgsqlCommand(
                $"SELECT {Fields} FROM club.entry WHERE tenant=1 AND venue=1 AND id=$1 FOR UPDATE",c);
            current.Parameters.AddWithValue(id);
            await using var r = await current.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) old = Read(r);
            if (old is null) throw new ClubFailure("denied");
        }
        // Two GiST inserts can otherwise wait for each other while checking exclusion.
        // Two-int advisory keys are disjoint from the bigint request key. Keep the constraints authoritative.
        await LockResources(c, old, cmd, ct);
        // Re-evaluate the clock and all transition rules only after the locks have been acquired.
        TariffSheet? sheet = null;
        if (cmd.Action is "book" or "move")
        {
            await TariffGate(c,ClubSite.Home,false,ct);
            sheet = await Prices(c,ClubSite.Home,ct);
        }
        var next = ClubRules.Apply(cmd, actor, old, await Now(c,ct),sheet);
        if (cmd.Action is "book" or "move")
        {
            if (actor == "admin") await RequireActive(c, next.Customer, ct);
            if (next.Coach)
            {
                await RequireActive(c, "coach", ct);
                if (http.RequestServices.GetRequiredService<ClubStaff>().Enabled)
                {
                    if (cmd.CoachId is null && cmd.Invitation is null) throw new ClubFailure("invalid");
                    next = next with { CoachId=await TakeCoach(c,cmd.CoachId ?? 0,next.Starts,old?.Id,ct) };
                }
                else if (cmd.CoachId is not null) throw new ClubFailure("invalid");
            }
        }
        if (cmd.Action is "book" or "move" or "repair")
            await ClaimOffer(c, next.Starts, next.Court, next.Coach, cmd.Invitation, ct);
        var result = await SaveEntry(c,cmd,old,next,provider,sheet,fingerprint,ct);
        await CommitWeb(tx,admission,ct);
        return result;
    }

    internal static async Task<ClubResult> SaveEntry(NpgsqlConnection c, ClubCommand cmd, ClubEntry? old,
        ClubEntry next, string? provider, TariffSheet? sheet, byte[] fingerprint, CancellationToken ct)
    {
        var price = ClubReceiptPrice.Capture(ClubSite.Home, cmd, next, sheet);
        var sql = old is null ? """
            INSERT INTO club.entry(tenant,venue,id,court,coach,starts,ends,price,status,payment,version,customer,coach_id)
            VALUES(1,1,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11) RETURNING number
            """ : """
            UPDATE club.entry SET court=$2,coach=$3,starts=$4,ends=$5,price=$6,status=$7,payment=$8,version=$9,
                coach_id=$11,provider=coalesce($12,provider)
            WHERE tenant=1 AND venue=1 AND id=$1 AND version=$10 RETURNING number
            """;
        await using var change = new NpgsqlCommand(sql,c);
        change.Parameters.AddWithValue(next.Id);
        change.Parameters.AddWithValue(next.Court);
        change.Parameters.AddWithValue(next.Coach);
        change.Parameters.AddWithValue(next.Starts.UtcDateTime);
        change.Parameters.AddWithValue(next.Starts.AddHours(1).UtcDateTime);
        change.Parameters.AddWithValue(next.Price);
        change.Parameters.AddWithValue(next.Status);
        change.Parameters.AddWithValue(next.Payment);
        change.Parameters.AddWithValue(next.Version);
        change.Parameters.AddWithValue(old is null ? (object)next.Customer : old.Version);
        change.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Integer,(object?)next.CoachId ?? DBNull.Value);
        if (old is not null)
            change.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)provider ?? DBNull.Value);
        if (await change.ExecuteScalarAsync(ct) is not long number) throw new ClubFailure("stale");

        await using var audit = new NpgsqlCommand("""
            INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot,tariff_revision)
            SELECT 1,1,club.actor(),$1,$2,$3,id,version,to_jsonb(e)||$6::jsonb,nullif($5,0) FROM club.entry e
            WHERE tenant=1 AND venue=1 AND id=$4
            """, c);
        audit.Parameters.AddWithValue(cmd.Key);
        audit.Parameters.AddWithValue(fingerprint);
        audit.Parameters.AddWithValue(cmd.Action);
        audit.Parameters.AddWithValue(next.Id);
        audit.Parameters.AddWithValue(sheet?.Revision ?? 0);
        audit.Parameters.AddWithValue(ClubReceiptPrice.Extension(price));
        if (await audit.ExecuteNonQueryAsync(ct) != 1) throw new ClubFailure("denied");
        return new(next.Id, ClubEntry.Reference(number), next.Version) { ReceiptPrice = price?.Amounts };
    }
}
