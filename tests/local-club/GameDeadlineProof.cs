using System.Diagnostics;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Exercise the same Board path used by the worker and the HTTP read. No wall-clock race or retries.
internal static class GameDeadlineProof
{
    internal static async Task Run(NpgsqlConnection fixture, NpgsqlConnectionStringBuilder games)
    {
        // Use the existing isolated RLS fixtures, before they are removed. A past open game with
        // too few players still needs a decision. The other tenant and venue must stay untouched.
        var game = new PlayEvent(new(2, 2, 0, 60, new("fifo", 10, true)),
            new DateTimeOffset(2001, 1, 1, 9, 0, 0, TimeSpan.Zero));
        await using (var seed = new NpgsqlCommand("""
            UPDATE club.game SET roster=$1::jsonb WHERE tenant=1 AND venue=1 AND revision=1
            """, fixture))
        {
            seed.Parameters.AddWithValue(JsonSerializer.Serialize(game));
            if (await seed.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Missing game fixture.");
        }

        await using var readers = NpgsqlDataSource.Create(games.ConnectionString);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        await using var tx = await fixture.BeginTransactionAsync(ct);
        await using (var hold = new NpgsqlCommand(
            "SELECT id FROM club.game WHERE tenant=1 AND venue=1 FOR UPDATE", fixture, tx))
            await hold.ExecuteNonQueryAsync(ct);
        var first = ClubStore.ProcessGameDeadlines(readers, null, ct);
        var second = ClubStore.ProcessGameDeadlines(readers, null, ct);
        // The second waiter can be queued behind the first one's tuple lock.
        await using var waits = new NpgsqlCommand("""
            WITH waiters AS MATERIALIZED (
                SELECT pid,pg_blocking_pids(pid) blockers FROM pg_stat_activity
                WHERE datname=current_database() AND usename='club_play'
            )
            SELECT count(*)=2 FROM waiters w WHERE pg_backend_pid()=ANY(w.blockers)
               OR EXISTS (SELECT FROM waiters x WHERE x.pid=ANY(w.blockers)
                          AND pg_backend_pid()=ANY(x.blockers))
            """, fixture, tx);
        var timer = Stopwatch.StartNew();
        while (await waits.ExecuteScalarAsync(ct) is not true)
        {
            if (first.IsCompleted || second.IsCompleted || timer.Elapsed > TimeSpan.FromSeconds(2))
                throw new InvalidOperationException("Expected two readers at the same deadline.");
            await Task.Delay(10, ct);
            await using var clear = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", fixture, tx);
            await clear.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        var pages = await Task.WhenAll(first, second);
        await using var check = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE tenant=1 AND venue=1 AND revision=2 AND roster->>'Phase'='decision')=1
               AND count(*) FILTER (WHERE (tenant,venue)<>(1,1) AND revision=1 AND roster='{}'::jsonb)=2
               AND count(*)=3 AND NOT EXISTS (SELECT FROM club.play_log)
            FROM club.game
            """, fixture);
        if (pages.Any(page => page is not null) || await check.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Deadline duplicated or another tenant's game changed.");
        Console.WriteLine("Open Play deadline: two blocked readers, one revision, decision, no command, other scopes unchanged.");
    }
}
