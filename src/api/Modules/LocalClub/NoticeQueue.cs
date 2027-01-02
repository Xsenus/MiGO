using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed record NoticeLease(Guid Id, Guid Token);
internal readonly record struct NoticeDelays(bool Delivery, bool FinalLease);

internal interface INoticeDelivery
{
    Task<List<NoticeLease>> Claim(CancellationToken ct);
    Task<int> Deliver(NoticeLease item, CancellationToken ct);
    Task<int> Fail(NoticeLease item, CancellationToken ct);
}

// One configured pair per worker in the fixture. No HTTP request supplies a scope.
// Claim is a separate transaction. The internal inbox shares a database with the queue.
internal sealed class NoticeQueue(NpgsqlDataSource data, int tenant, int venue) : INoticeDelivery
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

    // Both checks see the same scope, snapshot and cutoff, including locked
    // rows. An expired fourth lease awaits retirement, never another delivery.
    internal Task<NoticeDelays> ReadDelays(int minutes, CancellationToken ct) => Run<NoticeDelays>("""
        SELECT EXISTS (
            SELECT FROM club.outbox
            WHERE tenant=$1 AND venue=$2 AND state IN ('ready','leased')
              AND attempts<4 AND (state<>'leased' OR attempts>0)
              AND available_at<=statement_timestamp()-make_interval(mins=>$3)
        ), EXISTS (
            SELECT FROM club.outbox
            WHERE tenant=$1 AND venue=$2 AND state='leased' AND attempts=4
              AND available_at<=statement_timestamp()-make_interval(mins=>$3)
        )
        """,null,async command =>
        {
            command.Parameters.AddWithValue(minutes);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new(reader.GetBoolean(0),reader.GetBoolean(1));
        },ct);

    public Task<List<NoticeLease>> Claim(CancellationToken ct) => Run("""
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

    // Test the deadline on the locked row, including when a worker had to wait.
    private const string Owned = """
        WITH owned AS MATERIALIZED (
            SELECT id,available_at FROM club.outbox
            WHERE tenant=$1 AND venue=$2 AND id=$3 AND lease=$4 AND state='leased'
            FOR UPDATE
        )

        """;

    // Both writes commit together. No inbox read permission is needed, even for
    // an older worker's separately committed insert. Skip expired invitations.
    public Task<int> Deliver(NoticeLease item, CancellationToken ct) => Run(Owned + """
        , acknowledged AS (
            UPDATE club.outbox q SET state='done',lease=NULL
            FROM owned WHERE q.tenant=$1 AND q.venue=$2 AND q.id=owned.id
              AND owned.available_at>clock_timestamp()
            RETURNING q.tenant,q.venue,q.id,q.recipient,q.kind,q.starts,q.court,q.created,q.expires
        )
        INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
        SELECT tenant,venue,id,recipient,kind,starts,court,created,expires FROM acknowledged
        WHERE expires IS NULL OR expires>clock_timestamp()
        ON CONFLICT DO NOTHING
        """,item,q => q.ExecuteNonQueryAsync(ct),ct);

    // In particular, a lost commit response must never requeue a completed event.
    public Task<int> Fail(NoticeLease item, CancellationToken ct) => Run(Owned + """
        UPDATE club.outbox q SET
            state=CASE WHEN attempts>=4 THEN 'dead' ELSE 'ready' END,
            lease=NULL, available_at=clock_timestamp()+make_interval(secs=>power(2,attempts))
        FROM owned WHERE q.tenant=$1 AND q.venue=$2 AND q.id=owned.id
          AND owned.available_at>clock_timestamp()
        """,item,q => q.ExecuteNonQueryAsync(ct),ct);
}
