using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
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
