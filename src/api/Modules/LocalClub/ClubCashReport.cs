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
            return new { filter.Actor, filter.Date, filter.Start, number = filter.CashNumber,
                price, payment, matched, documents, total };
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            throw new ClubFailure("unsupported");
        }
    }
}
