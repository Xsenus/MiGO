using System.Data;
using Npgsql;

namespace MiGO.Api.Modules.Access;

internal enum SessionVerification { Unconfirmed, Current, Unavailable }

// Контракт хранит только авторитет уже подтверждённой серверной сессии. Нет token lookup, SDK, DI или маршрутов.
internal sealed class PostgresVerifiedSessionStore(NpgsqlDataSource reader)
{
    // Один statement/snapshot и часы PostgreSQL как для отдельной D1 сверки, так и для joined D2.
    // Использующий запрос добавляет объектные права; здесь проверяется только уже подтверждённая сессия.
    internal const string CurrentRowsSql = """
        WITH instant AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS observed)
        SELECT s.tenant_id,s.account_id,s.admission_id
        FROM migo_session_store.verified_session s
        JOIN migo_session_store.membership_admission m USING (tenant_id,account_id,admission_id)
        CROSS JOIN instant
        WHERE s.tenant_id=@tenant AND s.account_id=@subject AND s.session_id=@session
          AND s.revoked_at IS NULL AND m.revoked_at IS NULL AND m.admitted_at<=s.starts_at
          AND s.starts_at<=instant.observed AND instant.observed<s.expires_at
        """;

    internal async ValueTask<SessionVerification> VerifyAsync(StandSessionSelection verified, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!verified.Scope.Valid || verified.SessionId == Guid.Empty)
            return SessionVerification.Unconfirmed;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        try
        {
            await using var c = await reader.OpenConnectionAsync(token);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", c, tx))
                await readOnly.ExecuteNonQueryAsync(token);
            await using (var bind = new NpgsqlCommand("""
                SELECT set_config('migo.tenant_id', @tenant, true), set_config('migo.session_subject_id', @subject, true)
                """, c, tx))
            {
                bind.Parameters.AddWithValue("tenant", verified.Scope.TenantId.ToString("D"));
                bind.Parameters.AddWithValue("subject", verified.Scope.AccountId.ToString("D"));
                await bind.ExecuteNonQueryAsync(token);
            }

            await using var query = new NpgsqlCommand("SELECT EXISTS (" + CurrentRowsSql + ")", c, tx);
            query.Parameters.AddWithValue("tenant", verified.Scope.TenantId);
            query.Parameters.AddWithValue("subject", verified.Scope.AccountId);
            query.Parameters.AddWithValue("session", verified.SessionId);
            var current = await query.ExecuteScalarAsync(token) is true;
            await tx.CommitAsync(token);
            return current ? SessionVerification.Current : SessionVerification.Unconfirmed;
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return SessionVerification.Unavailable;
        }
    }
}
