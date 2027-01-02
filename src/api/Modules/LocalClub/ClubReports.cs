using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ReportFilter(string Actor, string? Date, bool DiscrepanciesOnly = false,
    bool DiscrepancySummary = false, string? Start = null, string? After = null, bool CompleteSummary = false,
    string? IssueNumber = null, string? IssueBefore = null, string? CashNumber = null, bool CashReview = false,
    bool IncludeCash = false, string? CashFilter = null, string? ReasonFilter = null, bool IncludeRefunds = false,
    bool IncludeDecisions = false);

internal sealed record OwnerDecisions(long Records, long Unreviewed, long Reopened, long Closed)
{
    internal void Validate(long checkedRecords, long paymentIssues, long flagged)
    {
        // A record with both a payment issue and disputed receipts counts once.
        if (Records < paymentIssues || Records > checkedRecords || Records - paymentIssues > flagged ||
            (flagged > 0 && Records == 0) || Unreviewed < 0 || Unreviewed > Records ||
            Reopened < 0 || Reopened > Records - Unreviewed || Closed != Records - Unreviewed - Reopened)
            throw new ClubFailure("invalid");
    }

    internal static OwnerDecisions? Read(NpgsqlDataReader reader)
    {
        var empty = reader.IsDBNull(9);
        for (var i = 10; i <= 12; i++)
            if (reader.IsDBNull(i) != empty) throw new ClubFailure("invalid");
        return empty ? null : new(reader.GetInt64(9),reader.GetInt64(10),reader.GetInt64(11),reader.GetInt64(12));
    }
}

internal static class ClubReports
{
    internal static async Task<IResult> Read(HttpContext http, ClubStore store, CancellationToken ct)
    {
        try
        {
            var filter = await http.Request.ReadFromJsonAsync<ReportFilter>(ct);
            if (filter?.Actor is not ("owner" or "finance") ||
                ((filter.DiscrepanciesOnly || filter.CashReview) && filter.Actor != "finance") ||
                ((filter.IssueNumber is not null || filter.CashNumber is not null || filter.IncludeRefunds) && filter.Actor != "finance") ||
                ((filter.DiscrepancySummary || filter.CompleteSummary || filter.IncludeCash || filter.IncludeDecisions)
                    && filter.Actor != "owner"))
                throw new ClubFailure("denied");
            if (filter.IncludeDecisions && !filter.IncludeCash) throw new ClubFailure("invalid");
            if (filter.IncludeRefunds && filter.CashNumber is null) throw new ClubFailure("invalid");
            if (filter.CashFilter is not null && (!filter.CashReview || filter.After is null ||
                filter.CashFilter is not ("issues" or "pending" or "complete"))) throw new ClubFailure("invalid");
            if (filter.ReasonFilter is not null && (!filter.DiscrepanciesOnly || filter.After is null ||
                filter.IssueNumber is not null || filter.CashNumber is not null)) throw new ClubFailure("invalid");
            if (filter.CashReview && (filter.DiscrepanciesOnly || filter.CashNumber is not null))
                throw new ClubFailure("invalid");
            if ((filter.IssueNumber is not null && !filter.DiscrepanciesOnly) ||
                (filter.IssueBefore is not null && filter.IssueNumber is null)) throw new ClubFailure("invalid");
            if ((filter.CompleteSummary && !filter.DiscrepancySummary) || (filter.IncludeCash && !filter.CompleteSummary))
                throw new ClubFailure("invalid");
            return Results.Json(await store.Report(http, filter, ct));
        }
        catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
        catch (ClubFailure error)
        {
            var status = error.Code switch { "limit" => 413, "denied" => 403, "unavailable" => 503, "unsupported" or "changed" => 409, _ => 400 };
            return Results.Json(new { error = error.Code }, statusCode: status);
        }
        catch (NpgsqlException) { return Results.Json(new { error = "unavailable" }, statusCode: 503); }
    }
}

internal sealed record CourtUsage(int Booked = 0, int Attended = 0, int Maintenance = 0, int Cancelled = 0)
{
    internal int Capacity => 12 - Maintenance;

    internal void Validate()
    {
        // A slot can be cancelled and resold repeatedly, but occupied only once.
        if (Maintenance is < 0 or > 12 || Booked < 0 || Booked > Capacity ||
            Attended < 0 || Attended > Booked || Cancelled < 0)
            throw new ClubFailure("unavailable");
    }
}

internal sealed partial class ClubStore
{
    // The cursor contains only the displayed local time and public reference.
    // Re-derive the scope and the end of the requested period for every page.
    private sealed record FinanceCursor(DateTimeOffset Slot, long Ref, long Seat)
    {
        public static FinanceCursor Parse(string value, DateTimeOffset first, DateTimeOffset until)
        {
            if (value.Length == 0) return new(first, 0, 0);
            if (value.Length is < 24 or > 59 || value[10] != 'T' || value[16] != '/')
                throw new ClubFailure("invalid");
            var slot = ClubRules.SlotTime(value[..10], value[11..16]);
            if (slot < first || slot >= until) throw new ClubFailure("invalid");
            return FromNumber(value[17..], slot);
        }

        public static FinanceCursor FromNumber(string value, DateTimeOffset slot = default)
        {
            var fields = value.Split('-');
            if (fields.Length is < 2 or > 3 ||
                !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                throw new ClubFailure("invalid");
            long seat = 0;
            if (fields.Length == 3 && (!long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out seat) || seat <= 0))
                throw new ClubFailure("invalid");
            var canonical = seat == 0 ? ClubEntry.Reference(number)
                : FormattableString.Invariant($"OP-{number:0000}-{seat}");
            if (value != canonical) throw new ClubFailure("invalid");
            return new(slot, number, seat);
        }
    }

    private sealed record PageInfo(string After, string? Last, bool More);
    private sealed record PagedReport(string Actor, string? Date,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Start,
        string[] Days, PageInfo Page, object Total, object Rows,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Csv = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CashFilter = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasonFilter = null);

    private const string FinancePageSql =
        "SELECT * FROM club.finance_page(1,1,$1,$2,$3,$4,$5) ORDER BY slot,ref,seat_no LIMIT 501";

    internal async Task<object> Report(HttpContext http, ReportFilter filter, CancellationToken ct)
    {
        await using var c = await data.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var admission = await BindWeb(tx, filter.Actor, http, ct);
        var (now, reasonMode, hasComplete, hasOwnerCash, hasDecisions) = filter.DiscrepanciesOnly || filter.CompleteSummary
            ? await ReportSource(c,ct) : (await Now(c,ct), ReasonMode.Standard, false, false, false);
        bool withCash = filter.IncludeCash && hasOwnerCash;
        bool withDecisions = filter.IncludeDecisions && withCash && hasDecisions && admission is not null;
        bool complete = filter.CompleteSummary && (hasComplete || withCash);
        var today = ClubRules.Midnight(now);
        var days = Enumerable.Range(0,7).Select(i => ClubRules.Date(today.AddDays(i))).ToArray();
        int offset = filter.Date is null ? 0 : Array.IndexOf(days,filter.Date);
        if (offset < 0) throw new ClubFailure("invalid");
        var first = today.AddDays(offset);
        int length = filter.Date is null ? days.Length : 1;
        var until = first.AddDays(length);
        bool owner = filter.Actor == "owner";
        // Narrow both projections before their shared 501st-row sentinel.
        // The game's local start is independent of payment and refund times.
        if (filter.Start is { } start)
        {
            if (owner || filter.Date is null || start.Length != 5) throw new ClubFailure("invalid");
            first = ClubRules.SlotTime(filter.Date, start);
            until = first.AddHours(1);
        }
        if (filter.CashNumber is not null)
        {
            if (filter.DiscrepanciesOnly || filter.After is not null || filter.Start is null)
                throw new ClubFailure("invalid");
            var cash = await CashReport(c, filter, first, until, ct);
            await CommitWeb(tx,admission,ct);
            return cash;
        }
        if (filter.IssueNumber is not null)
        {
            var history = await IssuePage(c, filter, first, until, ct);
            await CommitWeb(tx,admission,ct);
            return history;
        }
        if (owner && filter.After is not null) throw new ClubFailure("invalid");
        var cursor = filter.After is null ? null : FinanceCursor.Parse(filter.After, first, until);
        if (filter.CashReview)
        {
            var review = await CashRows(c, filter, days, cursor ?? new(first, 0, 0), until, ct);
            await CommitWeb(tx,admission,ct);
            return review;
        }
        if (filter.ReasonFilter is { } reasonFilter)
        {
            if (cursor is null || (reasonFilter != "all" && Cause(reasonFilter) != reasonFilter))
                throw new ClubFailure("invalid");
            var result = await SearchReasons(c, filter, days, cursor, until, ct);
            await CommitWeb(tx,admission,ct);
            return result;
        }
        var query = cursor is not null
            ? FinancePageSql
            : withDecisions ? "SELECT * FROM club.owner_decision_review(1,1,$1,$2) ORDER BY reason NULLS FIRST"
            : withCash ? "SELECT * FROM club.owner_cash_review(1,1,$1,$2) ORDER BY reason NULLS FIRST"
            : complete ? "SELECT reason,bookings,seats FROM club.complete_review(1,1,$1,$2)"
            : filter.DiscrepancySummary ? "SELECT reason,bookings,seats FROM club.review_totals(1,1,$1,$2)"
            : owner ? "SELECT play_date,court_no,booked,attended,maintenance,cancelled FROM club.court_hours(1,1,$1,$2)"
            : reasonMode == ReasonMode.Journal ? """
                SELECT ref,slot,NULL::bigint AS amount,state,payment_state,matched,NULL::text AS provider,seat_no,reason,codes,moments
                FROM club.finance_journal(1,1,$1,$2) ORDER BY slot,ref,seat_no LIMIT 501
                """
            : reasonMode == ReasonMode.Separate ? """
                SELECT ref,slot,NULL::bigint AS amount,state,payment_state,matched,NULL::text AS provider,seat_no,reason
                FROM club.finance_reasons(1,1,$1,$2) ORDER BY slot,ref,seat_no LIMIT 501
                """
            : FinanceQuery(filter.DiscrepanciesOnly);
        await using var cmd = new NpgsqlCommand(query,c);
        cmd.Parameters.AddWithValue((cursor?.Slot ?? first).UtcDateTime);
        cmd.Parameters.AddWithValue(until.UtcDateTime);
        if (cursor is not null)
        {
            cmd.Parameters.AddWithValue(cursor.Ref);
            cmd.Parameters.AddWithValue(cursor.Seat);
            cmd.Parameters.AddWithValue(filter.DiscrepanciesOnly);
        }
        object report;
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            report = filter switch
            {
                { DiscrepancySummary: true } => await Summary(reader, filter, days, complete, withCash, withDecisions, ct),
                { DiscrepanciesOnly: true } => await Discrepancies(reader, filter, days, ct),
                { Actor: "owner" } => await Usage(reader, filter, days, offset, length, ct),
                _ => await Finance(reader, filter, days, ct)
            };
        }
        catch (PostgresException e) when ((filter.DiscrepancySummary || cursor is not null) && e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            // A saved installation without this projection must not report an empty result.
            throw new ClubFailure("unsupported");
        }
        await CommitWeb(tx,admission,ct);
        return report;
    }

    private static async Task<object> Usage(NpgsqlDataReader reader, ReportFilter filter, string[] days,
        int offset, int length, CancellationToken ct)
    {
        if (reader.FieldCount != 6 || reader.GetDataTypeName(0) != "date")
            throw new ClubFailure("unavailable");
        for (int i = 1; i < 6; i++)
            if (reader.GetFieldType(i) != typeof(int)) throw new ClubFailure("unavailable");
        var source = new List<(string, int, CourtUsage)>(length * 3);
        while (await reader.ReadAsync(ct))
        {
            if (source.Count >= length * 3) throw new ClubFailure("unavailable");
            for (int i = 0; i < 6; i++)
                if (reader.IsDBNull(i)) throw new ClubFailure("unavailable");
            var date = reader.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            source.Add((date, reader.GetInt32(1), new(reader.GetInt32(2),reader.GetInt32(3),
                reader.GetInt32(4),reader.GetInt32(5))));
        }
        return CourtReport(filter, days, offset, length, source);
    }

    internal static object CourtReport(ReportFilter filter, string[] days, int offset, int length,
        IEnumerable<(string Date, int Court, CourtUsage Usage)> source)
    {
        // court_hours is sparse. Only an absent day/court pair may become zero.
        var activity = new Dictionary<(string,int),CourtUsage>();
        foreach (var (date, court, usage) in source)
        {
            usage.Validate();
            if (court is < 1 or > 3 || Array.IndexOf(days, date, offset, length) < 0 ||
                !activity.TryAdd((date,court),usage))
                throw new ClubFailure("unavailable");
        }
        var rows = new List<object>();
        var output = new StringBuilder("Дата игры;Корт;Часы брони;Посещения;Часы ремонта;Отмены;Часы без ремонта\r\n");
        for (int day = offset; day < offset + length; day++)
        {
            var date = days[day];
            for (int court = 1; court <= 3; court++)
            {
                var u = activity.GetValueOrDefault((date,court)) ?? new CourtUsage();
                rows.Add(new { date, court, u.Booked, u.Attended, u.Maintenance, u.Cancelled, u.Capacity });
                output.Append(CultureInfo.InvariantCulture,
                    $"{date};{court};{u.Booked};{u.Attended};{u.Maintenance};{u.Cancelled};{u.Capacity}\r\n");
            }
        }
        var values = activity.Values;
        int maintenance = values.Sum(s => s.Maintenance);
        var total = new
        {
            booked = values.Sum(s => s.Booked), attended = values.Sum(s => s.Attended),
            maintenance, cancelled = values.Sum(s => (long)s.Cancelled), capacity = rows.Count * 12 - maintenance
        };
        return new { filter.Actor, filter.Date, days, total, rows, csv = output.ToString() };
    }

    // Unclassified installations and upgraded legacy projections retain their
    // existing contracts. Resolve capabilities in the same snapshot as the page.
    private enum ReasonMode { Standard, Separate, Journal }

    private static async Task<(DateTimeOffset Now, ReasonMode Mode, bool Complete, bool OwnerCash, bool Decisions)> ReportSource(NpgsqlConnection c, CancellationToken ct)
    {
        const string sql = """
            SELECT clock_timestamp(),
                   to_regprocedure('club.finance_journal(int,int,timestamptz,timestamptz)') IS NOT NULL,
                   to_regprocedure('club.finance_reasons(int,int,timestamptz,timestamptz)') IS NOT NULL,
                   to_regprocedure('club.complete_review(int,int,timestamptz,timestamptz)') IS NOT NULL,
                   to_regprocedure('club.owner_cash_review(int,int,timestamptz,timestamptz)') IS NOT NULL,
                   to_regprocedure('club.owner_decision_review(int,int,timestamptz,timestamptz)') IS NOT NULL
            """;
        await using var cmd = new NpgsqlCommand(sql,c);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new ClubFailure("denied");
        return (new DateTimeOffset(reader.GetDateTime(0)),reader.GetBoolean(1) ? ReasonMode.Journal :
            reader.GetBoolean(2) ? ReasonMode.Separate : ReasonMode.Standard, reader.GetBoolean(3), reader.GetBoolean(4),
            reader.GetBoolean(5));
    }

    private sealed record Issue(string Recorded, string Reason);
    private sealed record IssueLog(List<Issue> Entries, bool HasEarlier);
    private sealed record Discrepancy(string Number, string Date, string Start, bool Seat, string Status, string Payment,
        string Reason, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IssueLog? Issues);

    private const string BoundaryPattern = "yyyyMMddHHmmssffffff";

    private static async Task<object> IssuePage(NpgsqlConnection c, ReportFilter filter, DateTimeOffset first,
        DateTimeOffset until, CancellationToken ct)
    {
        if (filter.Date is null || filter.Start is null || filter.After is not null ||
            filter.IssueNumber is not { Length: > 0 and <= 42 } number)
            throw new ClubFailure("invalid");
        var target = FinanceCursor.Parse($"{filter.Date}T{filter.Start}/{number}", first, until);
        DateTime? boundary = null;
        byte[]? marker = null;
        if (filter.IssueBefore is { } before)
        {
            if (before.Length != 84 || !DateTime.TryParseExact(before[..20], BoundaryPattern,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var at) || !before[20..].All(char.IsAsciiHexDigitLower))
                throw new ClubFailure("invalid");
            boundary = at;
            marker = Convert.FromHexString(before[20..]);
        }

        await using var cmd = new NpgsqlCommand("SELECT * FROM club.finance_issue_page(1,1,$1,$2,$3,$4,$5)",c);
        cmd.Parameters.AddWithValue(target.Slot.UtcDateTime);
        cmd.Parameters.AddWithValue(target.Ref);
        cmd.Parameters.AddWithValue(target.Seat);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.TimestampTz,(object?)boundary ?? DBNull.Value);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea,(object?)marker ?? DBNull.Value);
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new ClubFailure("changed");
            int limit = boundary.HasValue ? 10 : 20;
            var codes = reader.GetFieldValue<string[]>(0);
            var moments = reader.GetFieldValue<DateTime[]>(1);
            var log = ReadIssues(codes, moments, limit);
            if (reader.IsDBNull(2) == log.HasEarlier || (boundary.HasValue && moments[0] > boundary.Value))
                throw new ClubFailure("invalid");
            string? next = null;
            if (log.HasEarlier)
            {
                var token = reader.GetFieldValue<byte[]>(2);
                if (token.Length != 32) throw new ClubFailure("invalid");
                next = moments[limit-1].ToString(BoundaryPattern, CultureInfo.InvariantCulture)
                     + Convert.ToHexStringLower(token);
            }
            if (await reader.ReadAsync(ct)) throw new ClubFailure("invalid");
            return new { filter.Actor, filter.Date, filter.Start, number, before = filter.IssueBefore, log.Entries, next };
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            throw new ClubFailure("unsupported");
        }
    }

    private static IssueLog? Issues(NpgsqlDataReader reader)
    {
        if (reader.FieldCount == 9) return null;
        if (reader.IsDBNull(9) && reader.IsDBNull(10)) return null;
        if (reader.IsDBNull(9) || reader.IsDBNull(10)) throw new ClubFailure("invalid");
        var codes = reader.GetFieldValue<string[]>(9);
        var times = reader.GetFieldValue<DateTime[]>(10);
        return ReadIssues(codes, times, 10);
    }

    private static IssueLog ReadIssues(string[] codes, DateTime[] times, int limit)
    {
        if (codes.Length != times.Length || codes.Length < 1 || codes.Length > limit+1) throw new ClubFailure("invalid");
        var entries = new List<Issue>();
        for (var i = 0; i < codes.Length; i++)
        {
            if (codes[i] is not ("mismatch" or "conflict" or "reused" or "late" or "refund_conflict") ||
                (i > 0 && times[i] > times[i-1])) throw new ClubFailure("invalid");
            if (i < limit)
            {
                var recorded = ClubRules.Local(new DateTimeOffset(times[i]));
                entries.Add(new(recorded.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture), codes[i]));
            }
        }
        return new(entries, codes.Length > limit);
    }

    // Saved clubs can still have the earlier projections without a reason column.
    // Avoid serializing any records on the regular JSON/CSV path.
    private static string FinanceQuery(bool details)
    {
        const string fields = "ref,slot,amount,state,payment_state,matched,provider";
        const string cause = ", to_jsonb(r)->>'reason' AS reason";
        return $"""
            SELECT {fields},NULL::bigint AS seat_no{(details ? cause : "")} FROM club.reconciliation(1,1,$1,$2) r
            UNION ALL
            SELECT {fields},seat_no{(details ? cause : "")} FROM club.seat_reconciliation(1,1,$1,$2) r
            ORDER BY slot,ref,seat_no LIMIT 501
            """;
    }

    private static string ReportNumber(NpgsqlDataReader reader) => reader.IsDBNull(7)
        ? ClubEntry.Reference(reader.GetInt64(0))
        : FormattableString.Invariant($"OP-{reader.GetInt64(0):0000}-{reader.GetInt64(7)}");

    private static string Cause(string? reason) => reason switch
    {
        "receipt_history" or "latest_receipt" or "transition" or "refund_ack" or "unexpected_charge"
            or "payment_receipt" or "missing_order" or "order_details" or "payment_evidence"
            or "refund_balance" or "seat_roster" or "seat_log" or "seat_details" or "game_phase"
            or "seat_release" => reason,
        _ => "unclassified"
    };

    private static async Task<object> Summary(NpgsqlDataReader reader, ReportFilter filter, string[] days,
        bool complete, bool withCash, bool withDecisions, CancellationToken ct)
    {
        if (reader.FieldCount != (withDecisions ? 13 : withCash ? 9 : 3)) throw new ClubFailure("invalid");
        if (!await reader.ReadAsync(ct) || !reader.IsDBNull(0)) throw new ClubFailure("denied");
        int checkedBookings = reader.GetInt32(1), checkedSeats = reader.GetInt32(2);
        // A legacy projection returns a sentinel, never a reliable total above 500.
        bool large = (long)checkedBookings + checkedSeats > 500;
        if (large && !complete) throw new ClubFailure("limit");
        if (checkedBookings < 0 || checkedSeats < 0) throw new ClubFailure("invalid");
        var cash = withCash ? OwnerCash.Read(reader, checkedBookings == 0 && checkedSeats == 0) : null;
        var decisions = withDecisions ? OwnerDecisions.Read(reader) : null;
        long bookingDiscrepancies = 0, seatDiscrepancies = 0;
        var seen = new HashSet<string>();
        var rows = new List<object>();
        while (await reader.ReadAsync(ct))
        {
            if (withCash)
                for (var i = 3; i < reader.FieldCount; i++)
                    if (!reader.IsDBNull(i)) throw new ClubFailure("invalid");
            var reason = Cause(reader.GetString(0));
            int bookings = reader.GetInt32(1), seats = reader.GetInt32(2);
            if (bookings < 0 || seats < 0 || (bookings == 0 && seats == 0) || !seen.Add(reason))
                throw new ClubFailure("invalid");
            bookingDiscrepancies += bookings;
            seatDiscrepancies += seats;
            if (bookingDiscrepancies > checkedBookings || seatDiscrepancies > checkedSeats)
                throw new ClubFailure("invalid");
            rows.Add(new { reason, bookings, seats });
        }
        var total = new { checkedBookings, checkedSeats, bookingDiscrepancies, seatDiscrepancies };
        if (decisions is not null && cash is not null)
        {
            decisions.Validate((long)checkedBookings + checkedSeats, bookingDiscrepancies + seatDiscrepancies, cash.Flagged);
            if (large) return new { filter.Actor, filter.Date, days, total, rows, complete = true, cash, decisions };
            return new { filter.Actor, filter.Date, days, total, rows, cash, decisions };
        }
        if (cash is not null)
        {
            if (large) return new { filter.Actor, filter.Date, days, total, rows, complete = true, cash };
            return new { filter.Actor, filter.Date, days, total, rows, cash };
        }
        if (large) return new { filter.Actor, filter.Date, days, total, rows, complete = true };
        return new { filter.Actor, filter.Date, days, total, rows };
    }

    private static Discrepancy ReadReason(NpgsqlDataReader reader, string number, DateTimeOffset slot, string reason) =>
        new(number, ClubRules.Date(slot), ClubRules.Time(slot), !reader.IsDBNull(7),
            reader.GetString(3), reader.GetString(4), reason, Issues(reader));

    // The existing finance_page contract returns 500 records and one lookahead,
    // including matched payments. Seek by the 500th record even inside one game.
    // The public cursor, in contrast, refers to the last displayed discrepancy.
    private static async Task<PagedReport> SearchReasons(NpgsqlConnection c, ReportFilter filter, string[] days,
        FinanceCursor cursor, DateTimeOffset until, CancellationToken ct)
    {
        const int limit = 50;
        var rows = new List<Discrepancy>(limit);
        var byReason = new SortedDictionary<string,int>(StringComparer.Ordinal);
        long scanned = 0, throughLast = 0;
        string? last = null;
        PagedReport Result(bool more) => new(filter.Actor, filter.Date, filter.Start, days,
            new(filter.After!, last, more),
            new { checkedRows = more ? throughLast : scanned, discrepancies = rows.Count, byReason },
            rows, ReasonFilter: filter.ReasonFilter);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(7));
        var token = budget.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await using var cmd = new NpgsqlCommand(FinancePageSql, c);
                cmd.Parameters.AddWithValue(cursor.Slot.UtcDateTime);
                cmd.Parameters.AddWithValue(until.UtcDateTime);
                cmd.Parameters.AddWithValue(cursor.Ref);
                cmd.Parameters.AddWithValue(cursor.Seat);
                cmd.Parameters.AddWithValue(true);
                await using var reader = await cmd.ExecuteReaderAsync(token);
                FinanceCursor? boundary = null;
                for (int i = 1; i <= 500; i++)
                {
                    if (!await reader.ReadAsync(token)) return Result(false);
                    scanned++;
                    if (i == 500)
                        boundary = new(new DateTimeOffset(reader.GetDateTime(1)), reader.GetInt64(0),
                            reader.IsDBNull(7) ? 0L : reader.GetInt64(7));
                    if (reader.GetBoolean(5)) continue;
                    var reason = Cause(reader.IsDBNull(8) ? null : reader.GetString(8));
                    if (filter.ReasonFilter != "all" && reason != filter.ReasonFilter) continue;
                    // If there is a 51st match, do not count any part of the next search page.
                    if (rows.Count == limit) return Result(true);
                    var slot = ClubRules.Local(new DateTimeOffset(reader.GetDateTime(1)));
                    var row = ReadReason(reader, ReportNumber(reader), slot, reason);
                    rows.Add(row);
                    byReason[reason] = byReason.GetValueOrDefault(reason) + 1;
                    last = $"{row.Date}T{row.Start}/{row.Number}";
                    throughLast = scanned;
                }
                if (!await reader.ReadAsync(token)) return Result(false);
                if (boundary is null || boundary.Slot >= until ||
                    (boundary.Slot, boundary.Ref, boundary.Seat).CompareTo((cursor.Slot, cursor.Ref, cursor.Seat)) <= 0)
                    throw new ClubFailure("invalid");
                cursor = boundary;
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            throw new ClubFailure("unsupported");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new ClubFailure("unavailable");
        }
    }

    private static async Task<object> Discrepancies(NpgsqlDataReader reader, ReportFilter filter, string[] days,
        CancellationToken ct)
    {
        var rows = new List<Discrepancy>();
        var byReason = new SortedDictionary<string,int>(StringComparer.Ordinal);
        int checkedRows = 0;
        string? last = null;
        bool more = false;
        while (await reader.ReadAsync(ct))
        {
            // Apply the shared report cap before filtering, including all matching rows.
            if (checkedRows == 500)
            {
                if (filter.After is null) throw new ClubFailure("limit");
                more = true;
                break;
            }
            checkedRows++;
            if (reader.GetBoolean(5) && filter.After is null) continue;
            var slot = ClubRules.Local(new DateTimeOffset(reader.GetDateTime(1)));
            string number = ReportNumber(reader);
            if (filter.After is not null) last = $"{ClubRules.Date(slot)}T{ClubRules.Time(slot)}/{number}";
            if (reader.GetBoolean(5)) continue;
            string reason = Cause(reader.IsDBNull(8) ? null : reader.GetString(8));
            byReason[reason] = byReason.GetValueOrDefault(reason) + 1;
            rows.Add(ReadReason(reader, number, slot, reason));
        }
        var total = new { checkedRows, discrepancies = rows.Count, byReason };
        if (filter.After is not null)
            return new PagedReport(filter.Actor, filter.Date, filter.Start, days, new(filter.After, last, more), total, rows);
        if (filter.Start is not null) return new { filter.Actor, filter.Date, filter.Start, days, total, rows };
        return new { filter.Actor, filter.Date, days, total, rows };
    }

    private static async Task<object> Finance(NpgsqlDataReader reader, ReportFilter filter, string[] days,
        CancellationToken ct)
    {
        long collected = 0, refunded = 0, review = 0, requested = 0;
        int discrepancies = 0;
        var rows = new List<object>();
        string? last = null;
        bool more = false;
        var output = new StringBuilder("Номер;Дата игры;Время;Стоимость (коп.);Бронь;Оплата;Сверка;Чек;Тестовый провайдер\r\n");
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == 500)
            {
                if (filter.After is null) throw new ClubFailure("limit");
                more = true;
                break;
            }
            bool seat = !reader.IsDBNull(7);
            var provider = reader.IsDBNull(6) ? null : reader.GetString(6);
            var route = provider switch
            {
                "local" => "Симулятор клуба", "yookassa" => "ЮKassa", "tbank" => "Т-Банк",
                null => "", _ => throw new ClubFailure("invalid")
            };
            var number = ReportNumber(reader);
            var slot = ClubRules.Local(new DateTimeOffset(reader.GetDateTime(1)));
            string date = ClubRules.Date(slot), start = ClubRules.Time(slot);
            if (filter.After is not null) last = $"{date}T{start}/{number}";
            var price = reader.GetInt64(2);
            string status = reader.GetString(3), payment = reader.GetString(4);
            bool matched = reader.GetBoolean(5);
            if (payment != "unpaid") collected = checked(collected + price);
            if (payment == "refunded") refunded = checked(refunded + price);
            if (payment == "review") review = checked(review + price);
            if (payment == "requested") requested = checked(requested + price);
            if (!matched) discrepancies++;
            rows.Add(new { number, date, start, price, status, payment, matched, seat, provider });
            // Closed enum values and server-generated cells only. No submitted strings or customer data.
            var state = status switch { "attended" => "Посещение", "confirmed" => "Подтверждена", _ => "Отменена" };
            if (seat) state = status == "confirmed" ? "Место подтверждено" : "Место отменено";
            var pay = payment switch
            {
                "paid" => "Оплачено", "refunded" => "Возвращено",
                "review" => "Возврат на проверке", "requested" => "Запрошен возврат",
                _ => seat && price == 0 && matched ? "Бесплатно" : "Без оплаты"
            };
            var check = matched ? "Совпадает" : "Расхождение";
            output.Append(CultureInfo.InvariantCulture,
                $"{number};{date};{start};{price};{state};{pay};{check};Не выпускался;{route}\r\n");
        }
        var total = new { collected, refunded, review, requested, net = collected - refunded, discrepancies };
        var csv = output.ToString();
        if (filter.After is not null)
            return new PagedReport(filter.Actor, filter.Date, filter.Start, days, new(filter.After, last, more), total, rows, csv);
        if (filter.Start is not null) return new { filter.Actor, filter.Date, filter.Start, days, total, rows, csv };
        return new { filter.Actor, filter.Date, days, total, rows, csv };
    }
}
