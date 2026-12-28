using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed record NoticeLease(Guid Id, Guid Token);

// One configured pair per worker in the fixture. No HTTP request supplies a scope.
// Every step commits independently, including the idempotent inbox write before the final ACK.
internal sealed class NoticeQueue(NpgsqlDataSource data, int tenant, int venue)
{
    private async Task<T> Run<T>(string sql, NoticeLease? lease, Func<NpgsqlCommand, Task<T>> execute,
        CancellationToken ct)
    {
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var scope = new NpgsqlCommand("""
            SELECT set_config('club.tenant',$1::int::text,true),set_config('club.venue',$2::int::text,true),
                   set_config('lock_timeout','1000ms',true)
            """,connection);
        scope.Parameters.AddWithValue(tenant);
        scope.Parameters.AddWithValue(venue);
        await scope.ExecuteNonQueryAsync(ct);
        await using var command = new NpgsqlCommand(sql,connection);
        command.Parameters.AddWithValue(tenant);
        command.Parameters.AddWithValue(venue);
        if (lease is not null)
        {
            command.Parameters.AddWithValue(lease.Id);
            command.Parameters.AddWithValue(lease.Token);
        }
        var result = await execute(command);
        await tx.CommitAsync(ct);
        return result;
    }

    internal Task<List<NoticeLease>> Claim(CancellationToken ct) => Run("""
        WITH due AS (
            SELECT id FROM club.outbox WHERE tenant=$1 AND venue=$2 AND state IN ('ready','leased')
                AND available_at<=statement_timestamp()
            ORDER BY available_at,id LIMIT 8 FOR UPDATE SKIP LOCKED
        )
        UPDATE club.outbox q SET
            state=CASE WHEN q.attempts>=4 THEN 'dead' ELSE 'leased' END,
            attempts=least(q.attempts+1,4),
            available_at=clock_timestamp()+interval '20 seconds',
            lease=CASE WHEN q.attempts<4 THEN gen_random_uuid() END
        FROM due WHERE q.tenant=$1 AND q.venue=$2 AND q.id=due.id
        RETURNING q.id,q.lease
        """,null,async command =>
    {
        var items = new List<NoticeLease>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(1)) items.Add(new(reader.GetGuid(0),reader.GetGuid(1)));
        return items;
    },ct);

    internal Task<int> RouteMessages(CancellationToken ct) =>
        Run("SELECT club.simulate_channels($1,$2)",null,async q => (int)(await q.ExecuteScalarAsync(ct))!,ct);

    internal Task<int> SettleTestRefunds(CancellationToken ct) =>
        Run("SELECT club.simulate_refunds($1,$2)",null,q => q.ExecuteNonQueryAsync(ct),ct);

    internal Task<int> Deliver(NoticeLease item, CancellationToken ct) => Run("""
        INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
        SELECT tenant,venue,id,recipient,kind,starts,court,created,expires FROM club.outbox
          WHERE tenant=$1 AND venue=$2 AND id=$3 AND lease=$4 AND state='leased'
            AND available_at>clock_timestamp() AND (expires IS NULL OR expires>clock_timestamp())
        ON CONFLICT DO NOTHING
        """,item,q => q.ExecuteNonQueryAsync(ct),ct);

    internal Task<int> Finish(NoticeLease item, bool completed, CancellationToken ct) => Run("""
        UPDATE club.outbox SET
            state=CASE WHEN $5 THEN 'done' WHEN attempts>=4 THEN 'dead' ELSE 'ready' END,
            lease=NULL, available_at=clock_timestamp()+make_interval(secs=>power(2,attempts))
        WHERE tenant=$1 AND venue=$2 AND id=$3 AND state='leased' AND lease=$4 AND available_at>clock_timestamp()
        """,item,q =>
    {
        q.Parameters.AddWithValue(completed);
        return q.ExecuteNonQueryAsync(ct);
    },ct);
}
