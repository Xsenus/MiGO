using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed record ClubRefundTotals(long Reserved, long Returned, long Pending, long Unknown,
    long Confirmed, long Declined)
{
    internal const long MaxAmount = 9007199254740991;

    internal long Remainder(long price, long sale, long refunds, int documents)
    {
        if (price is <= 0 or > MaxAmount || price != sale || Reserved < 0 || Returned < 0 ||
            Reserved > price || Returned > price - Reserved || Returned != refunds ||
            Pending is < 0 or > MaxAmount || Unknown is < 0 or > MaxAmount ||
            Declined is < 0 or > MaxAmount || Confirmed is < 0 or > 499 ||
            Confirmed + 1 != documents || Pending + Unknown > Reserved || Confirmed > Returned ||
            (Pending + Unknown == 0) != (Reserved == 0) || (Confirmed == 0) != (Returned == 0))
            throw new ClubFailure("invalid");
        return price - Reserved - Returned;
    }
}

internal sealed partial class ClubStore
{
    // Reuse the cash transaction and its D2 binding. Only explicit detail reads
    // invoke this projection. No extra queries on lists, exports or owner summaries.
    private static async Task<object> RefundSummary(NpgsqlConnection c, FinanceCursor row, long price,
        long sale, long refunds, int documents, CancellationToken ct)
    {
        await using (var probe = new NpgsqlCommand(
            "SELECT to_regprocedure('club.finance_refunds(int,int,timestamptz,bigint,bigint)') IS NOT NULL", c))
            if (await probe.ExecuteScalarAsync(ct) is not true) return new { status = "unsupported" };
        await using var q = new NpgsqlCommand("""
            SELECT verdict,reserved,returned,pending,unknown_count,confirmed,declined
            FROM club.finance_refunds(1,1,$1,$2,$3) LIMIT 2
            """, c);
        q.Parameters.AddWithValue(row.Slot.UtcDateTime);
        q.Parameters.AddWithValue(row.Ref);
        q.Parameters.AddWithValue(row.Seat);
        await using var reader = await q.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new ClubFailure("changed");
        var status = reader.GetString(0);
        if (status != "verified")
        {
            if (status is not ("none" or "payment" or "balance" or "events") ||
                (status == "none" && documents != 0) ||
                !Enumerable.Range(1,6).All(reader.IsDBNull) || await reader.ReadAsync(ct))
                throw new ClubFailure("invalid");
            return new { status };
        }

        if (Enumerable.Range(1,6).Any(reader.IsDBNull)) throw new ClubFailure("invalid");
        var data = new ClubRefundTotals(reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3),
            reader.GetInt64(4),reader.GetInt64(5),reader.GetInt64(6));
        if (await reader.ReadAsync(ct)) throw new ClubFailure("invalid");
        var remainder = data.Remainder(price,sale,refunds,documents);
        return new { status, data.Reserved, data.Returned, remainder, data.Pending, data.Unknown,
            data.Confirmed, data.Declined };
    }
}
