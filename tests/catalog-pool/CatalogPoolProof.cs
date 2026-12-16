using Npgsql;

namespace MiGO.Catalog.PoolProbe;

internal sealed class CatalogPoolProof(NpgsqlDataSource source, string cluster)
{
    private static readonly Guid ClubA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid ClubB = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Site1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Site2 = Guid.Parse("20000000-0000-0000-0000-000000000002");

    internal async Task RunAsync(CancellationToken token)
    {
        int backend;
        await using (var initial = await source.OpenConnectionAsync(token))
        {
            backend = await VerifyUnscopedAsync(initial, expectedBackend: null, token);
        }

        await EndedAttemptAsync(backend, ClubA, commit: true, token);
        await EndedAttemptAsync(backend, ClubB, commit: false, token);
        Console.WriteLine($"Catalog pool: PID {backend} reused after real commit/rollback; clean before and after re-lease.");
        await SavepointsAsync(backend, token);
        await InterruptedBindAsync(backend, token);
        Console.WriteLine("Catalog pool: both savepoints and cancelled bind required a new explicit scope or attempt.");
        await FaultAndRetryAsync(backend, "57014",
            "SET LOCAL statement_timeout = '25ms'; SELECT pg_sleep(1);", retry: false, token);
        await FaultAndRetryAsync(backend, "40001", """
            DO $$ BEGIN RAISE EXCEPTION 'synthetic serialization failure' USING ERRCODE='40001'; END $$;
            """, retry: true, token);
        Console.WriteLine("Catalog pool: PostgreSQL 57014/40001, failed attempts closed; retry used a new transaction ID.");

        // Реально закрываем свободный физический backend; следующий логический lease должен получить новый.
        source.Clear();
        await using (var rebuilt = await source.OpenConnectionAsync(token))
        {
            var next = await VerifyUnscopedAsync(rebuilt, expectedBackend: null, token);
            Require(next != backend, "После Clear не доказана замена физического backend.");
            Console.WriteLine($"Catalog pool: replacement PID {next} had no context before binding.");
            await using (var attempt = await TenantReadAttempt.BeginAsync(rebuilt, ClubB, token))
            {
                await RequireClosedAsync(attempt, token);
                await attempt.BindAsync(token);
                VerifyClub(await attempt.ReadEfAndRawAsync(token), ClubB);
                await attempt.EndAsync(commit: true, token);
            }

            await VerifyUnscopedAsync(rebuilt, next, token);
        }

        Console.WriteLine("Catalog pool: one Npgsql backend on reuse; EF/raw one connection and transaction; commit/rollback, savepoints, cancellation, retry and rebuilt backend verified.");
    }

    private async Task EndedAttemptAsync(int backend, Guid club, bool commit, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await VerifyUnscopedAsync(connection, backend, token);
        await using (var attempt = await TenantReadAttempt.BeginAsync(connection, club, token))
        {
            await RequireClosedAsync(attempt, token);
            await attempt.BindAsync(token);
            VerifyClub(await attempt.ReadEfAndRawAsync(token), club);
            await attempt.EndAsync(commit, token);
            await RequireClosedAsync(attempt, token);
            await RequireRebindRejectedAsync(attempt, token);
        }

        // До возврата в пул: пустоту обеспечивает окончание транзакции, не только reset Npgsql.
        await VerifyUnscopedAsync(connection, backend, token);
    }

    private async Task SavepointsAsync(int backend, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await VerifyUnscopedAsync(connection, backend, token);
        await using (var attempt = await TenantReadAttempt.BeginAsync(connection, ClubA, token))
        {
            await attempt.SaveAsync("before_scope", token);
            await attempt.BindAsync(token);
            var first = await attempt.ReadEfAndRawAsync(token);
            VerifyClub(first, ClubA);
            await attempt.RollbackToAsync("before_scope", token);
            Require(await attempt.ObserveScopeAsync(token) is null, "ROLLBACK TO до GUC не снял область.");
            await RequireClosedAsync(attempt, token);
            await attempt.BindAsync(token);
            var rebound = await attempt.ReadEfAndRawAsync(token);
            VerifyClub(rebound, ClubA);
            Require(first.TransactionId == rebound.TransactionId, "Сохранение области подменило физическую транзакцию.");

            await attempt.SaveAsync("after_scope", token);
            await attempt.RollbackToAsync("after_scope", token);
            Require(await attempt.ObserveScopeAsync(token) == ClubA, "Потеряна область, установленная до savepoint.");
            await RequireClosedAsync(attempt, token);
            await attempt.BindAsync(token);
            var after = await attempt.ReadEfAndRawAsync(token);
            VerifyClub(after, ClubA);
            Require(after.TransactionId == first.TransactionId, "После savepoint неожиданно началась новая транзакция.");
            await attempt.EndAsync(commit: false, token);
        }

        await VerifyUnscopedAsync(connection, backend, token);
    }

    private async Task InterruptedBindAsync(int backend, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await VerifyUnscopedAsync(connection, backend, token);
        await using (var attempt = await TenantReadAttempt.BeginAsync(connection, ClubA, token))
        {
            await attempt.BindAsync(token);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var observed = false;
            try
            {
                await attempt.BindAsync(cancelled.Token);
            }
            catch (OperationCanceledException)
            {
                observed = true;
            }

            Require(observed, "Прерывание не остановило установку области.");
            await RequireClosedAsync(attempt, token);
            await RequireRebindRejectedAsync(attempt, token);
            await attempt.EndAsync(commit: false, token);
        }

        await VerifyUnscopedAsync(connection, backend, token);
    }

    private async Task FaultAndRetryAsync(int backend, string sqlState, string fault, bool retry, CancellationToken token)
    {
        string firstTransaction;
        await using (var connection = await source.OpenConnectionAsync(token))
        {
            await VerifyUnscopedAsync(connection, backend, token);
            await using (var attempt = await TenantReadAttempt.BeginAsync(connection, ClubA, token))
            {
                await attempt.BindAsync(token);
                var first = await attempt.ReadEfAndRawAsync(token);
                VerifyClub(first, ClubA);
                firstTransaction = first.TransactionId;

                var rejected = false;
                try
                {
                    await attempt.FaultAsync(fault, token);
                }
                catch (PostgresException error) when (error.SqlState == sqlState)
                {
                    rejected = true;
                }

                Require(rejected, "PostgreSQL не подтвердил ожидаемый synthetic SQLSTATE.");
                await RequireClosedAsync(attempt, token);
                await RequireRebindRejectedAsync(attempt, token);
                // Без COMMIT: Dispose откатывает прерванную попытку, даже если клиентский шаг оборвался.
            }

            await VerifyUnscopedAsync(connection, backend, token);
        }

        await using var next = await source.OpenConnectionAsync(token);
        await VerifyUnscopedAsync(next, backend, token);
        if (!retry)
        {
            return;
        }

        await using (var retryAttempt = await TenantReadAttempt.BeginAsync(next, ClubA, token))
        {
            await RequireClosedAsync(retryAttempt, token);
            await retryAttempt.BindAsync(token);
            var second = await retryAttempt.ReadEfAndRawAsync(token);
            VerifyClub(second, ClubA);
            Require(second.TransactionId != firstTransaction, "Retry повторил запрос в старой транзакции.");
            await retryAttempt.EndAsync(commit: true, token);
        }

        await VerifyUnscopedAsync(next, backend, token);
    }

    private async Task<int> VerifyUnscopedAsync(NpgsqlConnection connection, int? expectedBackend, CancellationToken token)
    {
        await using var probe = new NpgsqlCommand("""
            SELECT pg_backend_pid(),
              current_database() = 'migo_stand' AND session_user = 'migo_api' AND current_user = session_user
              AND current_setting('migo.stand_run', true) = @run AND inet_server_addr() IS NULL
              AND current_setting('listen_addresses') = ''
              AND current_setting('server_version_num')::integer / 10000 = 18,
              migo_catalog.tenant_scope() IS NULL
              AND NOT EXISTS (SELECT FROM migo_catalog.tenant)
              AND NOT EXISTS (SELECT FROM migo_catalog.venue)
            """, connection);
        probe.Parameters.AddWithValue("run", cluster);
        await using var reader = await probe.ExecuteReaderAsync(token);
        Require(await reader.ReadAsync(token) && !reader.IsDBNull(1) && reader.GetBoolean(1) && reader.GetBoolean(2),
            "Неверный кластер/роль/транспорт или данные видимы без области.");
        var backend = reader.GetInt32(0);
        Require(backend > 0 && backend == connection.ProcessID && (expectedBackend is null || backend == expectedBackend),
            "Нет ожидаемого физического backend единственного пула.");
        return backend;
    }

    private static async Task RequireClosedAsync(TenantReadAttempt attempt, CancellationToken token)
    {
        try
        {
            await attempt.ReadEfAndRawAsync(token);
        }
        catch (ScopeNotBound)
        {
            return;
        }

        throw new ProofFailure("Обращение EF/raw прошло без повторного связывания области.");
    }

    private static async Task RequireRebindRejectedAsync(TenantReadAttempt attempt, CancellationToken token)
    {
        try
        {
            await attempt.BindAsync(token);
        }
        catch (ScopeNotBound)
        {
            return;
        }

        throw new ProofFailure("Завершённую или сломанную попытку не удалось заблокировать.");
    }

    private static void VerifyClub(ScopeSnapshot snapshot, Guid club)
    {
        var venues = club == ClubA ? new[] { Site1, Site2 } : [Site1];
        var zones = club == ClubA ? new[] { "Europe/Berlin", "Asia/Novosibirsk" } : ["UTC"];
        Require(snapshot.Scope == club && snapshot.Tenants.SequenceEqual([club]) &&
                snapshot.Venues.SequenceEqual(venues) && snapshot.Zones.SequenceEqual(zones),
            "EF/raw увидели чужой клуб или неполный состав A1/A2/B.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ProofFailure(message);
        }
    }
}
