using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    private sealed record CashTotals(long Sale = 0, long Refunds = 0, long VerifiedSale = 0, long VerifiedRefunds = 0,
        long Confirmed = 0, long Pending = 0, long Unknown = 0, long Declined = 0, long Flagged = 0)
    {
        public static CashTotals Read(NpgsqlDataReader reader) => new(reader.GetInt64(8), reader.GetInt64(9),
            reader.GetInt64(10), reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14),
            reader.GetInt64(15), reader.GetInt64(16));

        public bool Matches(string? filter)
        {
            bool issues = Unknown > 0 || Declined > 0 || Flagged > 0;
            return filter switch
            {
                null => true,
                "issues" => issues,
                "pending" => Pending > 0,
                "complete" => Confirmed > 0 && !issues && Pending == 0,
                _ => throw new ClubFailure("invalid")
            };
        }

        // Keep every total exact in the browser as well as in PostgreSQL.
        private static long Sum(long a, long b) =>
            b < 0 || b > 9007199254740991 - a ? throw new ClubFailure("invalid") : a + b;

        public CashTotals Add(CashTotals row) => new(Sum(Sale, row.Sale), Sum(Refunds, row.Refunds),
            Sum(VerifiedSale, row.VerifiedSale), Sum(VerifiedRefunds, row.VerifiedRefunds),
            Sum(Confirmed, row.Confirmed), Sum(Pending, row.Pending), Sum(Unknown, row.Unknown),
            Sum(Declined, row.Declined), Sum(Flagged, row.Flagged));
    }

    private sealed record OwnerCash(long Documents, long Confirmed, long Pending, long Unknown, long Declined, long Flagged)
    {
        public static OwnerCash Read(NpgsqlDataReader reader, bool emptyPeriod)
        {
            // Validate the partition before crossing the API boundary, even on a saved installation.
            for (var i = 3; i <= 8; i++)
                if (reader.IsDBNull(i) || reader.GetInt64(i) is < 0 or > 9007199254740991)
                    throw new ClubFailure("invalid");
            var result = new OwnerCash(reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
                reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8));
            if ((emptyPeriod && result.Documents != 0) ||
                result.Documents != result.Confirmed + result.Pending + result.Unknown + result.Declined + result.Flagged)
                throw new ClubFailure("invalid");
            return result;
        }
    }

    // The D2 admission, seven-day bounds and all 500-row windows share one
    // repeatable-read transaction. Only the last *match* is a public cursor.
    private static async Task<object> CashRows(NpgsqlConnection c, ReportFilter filter, string[] days,
        FinanceCursor cursor, DateTimeOffset until,
        CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (filter.CashFilter is not null) budget.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            return await ReadCashRows(c, filter, days, cursor, until, budget.Token);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            throw new ClubFailure("unsupported");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            // Never report an interrupted search as a successful empty or partial page.
            throw new ClubFailure("unavailable");
        }
    }

    private static async Task<object> ReadCashRows(NpgsqlConnection c, ReportFilter filter, string[] days,
        FinanceCursor cursor, DateTimeOffset until,
        CancellationToken ct)
    {
        var total = new CashTotals();
        var rows = new List<object>();
        string? last = null;
        bool more = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using var cmd = new NpgsqlCommand(
                "SELECT * FROM club.finance_cash_page(1,1,$1,$2,$3,$4) ORDER BY slot,ref,seat_no LIMIT 501", c);
            cmd.Parameters.AddWithValue(cursor.Slot.UtcDateTime);
            cmd.Parameters.AddWithValue(until.UtcDateTime);
            cmd.Parameters.AddWithValue(cursor.Ref);
            cmd.Parameters.AddWithValue(cursor.Seat);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            int scanned = 0;
            FinanceCursor? boundary = null;
            while (await reader.ReadAsync(ct))
            {
                if (++scanned == 501)
                {
                    if (filter.After is null) throw new ClubFailure("limit");
                    more = filter.CashFilter is null;
                    break;
                }
                bool seat = !reader.IsDBNull(7);
                if (scanned == 500 && filter.CashFilter is not null)
                    boundary = new(new DateTimeOffset(reader.GetDateTime(1)), reader.GetInt64(0), seat ? reader.GetInt64(7) : 0L);
                var cash = CashTotals.Read(reader);
                if (!cash.Matches(filter.CashFilter)) continue;
                if (filter.CashFilter is not null && rows.Count == 50)
                {
                    more = true;
                    break;
                }

                var number = ReportNumber(reader);
                var slot = ClubRules.Local(new DateTimeOffset(reader.GetDateTime(1)));
                string date = ClubRules.Date(slot), start = ClubRules.Time(slot);
                var provider = reader.IsDBNull(6) ? null : reader.GetString(6);
                if (provider is not (null or "local" or "yookassa" or "tbank")) throw new ClubFailure("invalid");
                if (filter.After is not null) last = $"{date}T{start}/{number}";
                total = total.Add(cash);
                rows.Add(new { number, date, start, price = reader.GetInt64(2), status = reader.GetString(3),
                    payment = reader.GetString(4), matched = reader.GetBoolean(5), seat, provider, cash });
            }
            if (more || scanned < 501) break;
            // Row 501 belongs to the next window, even if it is the only match.
            if (boundary is null || boundary.Slot >= until ||
                (boundary.Slot, boundary.Ref, boundary.Seat).CompareTo((cursor.Slot, cursor.Ref, cursor.Seat)) <= 0)
                throw new ClubFailure("invalid");
            cursor = boundary;
        }
        if (filter.After is not null)
            return new PagedReport(filter.Actor, filter.Date, filter.Start, days, new(filter.After, last, more),
                total, rows, CashFilter: filter.CashFilter);
        if (filter.Start is not null) return new { filter.Actor, filter.Date, filter.Start, days, total, rows };
        return new { filter.Actor, filter.Date, days, total, rows };
    }

    private sealed record CashDocument(string Kind, long Amount, string Status, string? Reason);

    private static async Task<object> CashReport(NpgsqlConnection c, ReportFilter filter, DateTimeOffset first,
        DateTimeOffset until, CancellationToken ct)
    {
        var row = FinanceCursor.Parse($"{filter.Date}T{filter.Start}/{filter.CashNumber}", first, until);
        await using var cmd = new NpgsqlCommand("""
            SELECT price,payment,matched,ordinal,operation,amount,status,reason
            FROM club.finance_cash(1,1,$1,$2,$3) ORDER BY ordinal LIMIT 501
            """, c);
        cmd.Parameters.AddWithValue(first.UtcDateTime);
        cmd.Parameters.AddWithValue(row.Ref);
        cmd.Parameters.AddWithValue(row.Seat);
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new ClubFailure("changed");
            var price = reader.GetInt64(0);
            var payment = reader.GetString(1);
            var matched = reader.GetBoolean(2);
            var documents = new List<CashDocument>();
            long sale = 0, refunds = 0, verifiedSale = 0, verifiedRefunds = 0;
            do
            {
                // A left join keeps an unpaid/free row distinct from a missing booking.
                if (reader.IsDBNull(3)) continue;
                if (documents.Count >= 500) throw new ClubFailure("limit");
                var kind = reader.GetString(4);
                var amount = reader.GetInt64(5);
                var status = reader.GetString(6);
                var reason = reader.IsDBNull(7) ? null : reader.GetString(7);
                if (reader.GetInt64(3) != documents.Count + 1 || kind != (documents.Count == 0 ? "sale" : "refund")
                    || amount <= 0 || amount > 9007199254740991
                    || status is not ("pending" or "unknown" or "confirmed" or "declined")
                    || reason is not (null or "evidence" or "mismatch" or "conflict" or "reused"))
                    throw new ClubFailure("invalid");
                var verified = status == "confirmed" && reason is null;
                if (kind == "sale")
                {
                    sale = amount;
                    if (verified) verifiedSale = amount;
                }
                else
                {
                    if (amount > sale - refunds) throw new ClubFailure("invalid");
                    refunds += amount;
                    if (verified) verifiedRefunds += amount;
                }
                documents.Add(new(kind,amount,status,reason));
            } while (await reader.ReadAsync(ct));
            var total = new { sale, refunds, verifiedSale, verifiedRefunds };
            if (filter.IncludeRefunds)
            {
                await reader.CloseAsync();
                var refund = await RefundSummary(c, row, price, sale, refunds, documents.Count, ct);
                return new { filter.Actor, filter.Date, filter.Start, number = filter.CashNumber,
                    price, payment, matched, documents, total, refund };
            }
            return new { filter.Actor, filter.Date, filter.Start, number = filter.CashNumber,
                price, payment, matched, documents, total };
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            throw new ClubFailure("unsupported");
        }
    }
}
