using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

// A calendar number is text, including its leading zeroes. A time is always the
// original local slot in this club, regardless of subsequent changes to the entry.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ClubReceiptSearch(Guid Run, string? Number, string? Date, string? Start, int? Court)
{
    internal static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false, MaxDepth = 2
    };

    internal (long Number, DateTimeOffset? Time) Parse()
    {
        if (Run == Guid.Empty) throw new ClubFailure("invalid");
        if (Number is null && Court is >= 1 and <= 3 && Date?.Length == 10 && Start?.Length == 5)
            return (0, ClubRules.SlotTime(Date, Start));
        if (Number is { Length: >= 7 and <= 22 } && Date is null && Start is null && Court is null &&
            long.TryParse(Number.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
            n > 0 && ClubEntry.Reference(n) == Number)
            return (n, null);
        throw new ClubFailure("invalid");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ClientReceiptSearch(string Actor, ClubReceiptSearch Query)
{
    internal static async Task<ClientReceiptSearch> Read(HttpRequest request, CancellationToken ct)
    {
        var input = await request.ReadFromJsonAsync<ClientReceiptSearch>(ClubReceiptSearch.Settings, ct);
        if (input?.Actor is not ("player" or "guest") || input.Query is null) throw new ClubFailure("invalid");
        return input;
    }
}

internal sealed record ClubOriginalReceipt(Guid Id, string Number, string Date, string Start, int Court,
    string Kind, ClubAmounts? Price, int CurrentVersion);

internal sealed partial class ClubStore
{
    internal async Task<IResult> OriginalReceipt(HttpContext http, Guid run, CancellationToken ct, bool client = false)
    {
        try
        {
            var profile = client ? await ClientReceiptSearch.Read(http.Request, ct) : null;
            var input = profile?.Query ?? await http.Request.ReadFromJsonAsync<ClubReceiptSearch>(ClubReceiptSearch.Settings, ct)
                ?? throw new ClubFailure("invalid");
            var (number, time) = input.Parse();
            await using var c = await data.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            // The common D2 admission uses FOR SHARE. Only read the original v1 and its current version.
            var access = profile is null ? await BindWeb(tx, "admin", http, ct)
                : (await BindProfile(tx, profile.Actor, http, ct)).Item2;
            if (access is null || access.Staff == client) throw new ClubFailure("denied");
            if (input.Run != run) throw new ClubFailure("reset");
            var receipt = await ReadOriginalReceipt(c, number, time, input.Court, ct, client);
            await CommitWeb(tx, access, ct);
            if (client) return Results.Json(new { run, clientPartition = CalendarPartition.For(access.Scope), receipt });
            return Results.Json(new { run, receipt });
        }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure e) when (e.Code is "invalid" or "denied" or "reset")
        {
            return Results.Json(new { error = e.Code }, statusCode: e.Code switch
            {
                "denied" => 403, "reset" => 409, _ => 400
            });
        }
        catch (Exception e) when (e is ClubFailure or NpgsqlException or TimeoutException)
        {
            return Results.Json(new { error = "unavailable" }, statusCode: 503);
        }
    }

    // The disposable PG18 check explains this same command under club_runtime.
    internal static NpgsqlCommand OriginalReceiptQuery(NpgsqlConnection c,
        long number, DateTimeOffset? time, int? court, bool client = false)
    {
        const string select = """
            SELECT e.id,e.number,e.version,r.action,r.request_id,r.fingerprint,r.tariff_revision,
              (r.snapshot->>'starts')::timestamptz,(r.snapshot->>'court')::int,
              (r.snapshot->>'coach')::boolean,(r.snapshot->>'coach_id')::int,
              (r.snapshot->>'price')::bigint,r.snapshot->'pricing',e.customer,
              r.snapshot @> jsonb_build_object('id',e.id,'number',e.number,'tenant',e.tenant,'venue',e.venue,
                 'version',1,'currency','RUB','customer',e.customer,'payment','unpaid',
                 'status',CASE r.action WHEN 'repair' THEN 'maintenance' ELSE 'confirmed' END)
              AND (r.snapshot->>'ends')::timestamptz=(r.snapshot->>'starts')::timestamptz+interval '1 hour'
            FROM club.receipt r JOIN club.entry e
              ON (e.tenant,e.venue,e.id)=(r.tenant,r.venue,r.entry_id)
            WHERE r.tenant=1 AND r.venue=1 AND r.actor=club.actor() AND r.staff_id=club.staff_id()
              AND r.version=1
            """;
        // Even a booking for this customer is not their own original request if a staff member made it.
        var own = client
            ? " AND r.actor IN ('player','guest') AND e.customer=r.actor AND r.action='book'"
            : " AND r.actor='admin' AND r.action IN ('book','repair')";
        // Every edit advances the version. The calendar index can narrow untouched entries.
        // Keep ALL revisions even when another administrator moved the booking to a different
        // court or day. Only the original receipt can establish the requested slot.
        const string slot = """
            AND ((e.starts=$1 AND e.court=$2) OR e.version>1)
            AND (r.snapshot->>'starts')::timestamptz=$1 AND (r.snapshot->>'court')::int=$2 LIMIT 2
            """;
        return time is { } start
            ? Query(c, select + own + " " + slot, start.UtcDateTime, court!.Value)
            : Query(c, select + own + " AND e.number=$1 LIMIT 2", number);
    }

    internal static async Task<ClubOriginalReceipt?> ReadOriginalReceipt(NpgsqlConnection c,
        long number, DateTimeOffset? time, int? court, CancellationToken ct, bool client = false)
    {
        await using var q = OriginalReceiptQuery(c, number, time, court, client);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.IsDBNull(14) || !r.GetBoolean(14) ||
            r.IsDBNull(7) || r.IsDBNull(8) || r.IsDBNull(9) || r.IsDBNull(11)) return null;
        var id = r.GetGuid(0);
        var reference = ClubEntry.Reference(r.GetInt64(1));
        var version = r.GetInt32(2);
        var action = r.GetString(3);
        var local = ClubRules.Local(new DateTimeOffset(r.GetDateTime(7)));
        var date = ClubRules.Date(local);
        var hour = ClubRules.Time(local);
        var originalCourt = r.GetInt32(8);
        var coached = r.GetBoolean(9);
        int? coachId = r.IsDBNull(10) ? null : r.GetInt32(10);
        var total = r.GetInt64(11);
        var customer = r.GetString(13);
        var repair = action == "repair";
        if (client && (action != "book" || customer is not ("player" or "guest"))) return null;
        if (id == Guid.Empty || version < 1 || r.GetInt64(1) < 1 || ClubRules.SlotTime(date, hour) != local ||
            (repair && (coached || coachId != null || customer != "admin" || total != 0 ||
                !r.IsDBNull(6) || !r.IsDBNull(12)))) return null;

        var cmd = new ClubCommand(r.GetGuid(4), action, null, null, date, hour, originalCourt,
            repair ? null : coached, repair ? null : total, repair || client ? null : customer, CoachId: coachId);
        if (!cmd.ValidFor(client ? customer : "admin")) return null;
        var amounts = ClubReceiptPrice.Read(r.IsDBNull(12) ? null : r.GetString(12), ClubSite.Home,
            cmd, id, 1, r.IsDBNull(6) ? null : r.GetInt32(6), true);
        if (!repair && amounts is null) return null;
        // Old coached commands omitted the split. Both forms must match the stored request, never today's rate.
        var fingerprint = r.GetFieldValue<byte[]>(5);
        bool Matches(ClubCommand original) =>
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(original)), fingerprint);
        if (!Matches(cmd) && !(coached && amounts != null && Matches(cmd with { ExpectedCourtPrice = amounts.Court })))
            return null;
        if (await r.ReadAsync(ct)) return null; // Rebooking the same slot must not select an arbitrary receipt.
        return new(id, reference, date, hour, originalCourt, action, amounts, version);
    }
}
