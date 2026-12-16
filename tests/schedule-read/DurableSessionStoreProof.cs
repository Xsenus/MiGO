using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static class DurableSessionStoreProof
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Actor = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid OriginalAdmission = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private static readonly Guid NewAdmission = Guid.Parse("70000000-0000-0000-0000-000000000003");

    internal static async Task<int> RunAsync(string path, bool restored)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var credentials = new string?[restored ? 1 : 3];
        for (var i = 0; i < credentials.Length; i++)
        {
            credentials[i] = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(credentials[i]))
                return 2;
        }

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            var ct = limit.Token;
            await using var reader = PersistentBookingMoveProof.Source(socket, "migo_session_probe_reader", credentials[0]!, proveNoReset: true);
            var api = new PostgresVerifiedSessionStore(reader);
            var pid = await CheckReaderAsync(reader, socket.Run, ct);
            await ExpectAsync(Session(A, 1), !restored);
            await ExpectAsync(Session(A, 2), !restored);
            await ExpectAsync(Session(A, 3), false);
            await ExpectAsync(Session(A, 4), false);
            await ExpectAsync(Session(B, 5), true);
            await ExpectAsync(Session(B, 1), false);
            await ExpectAsync(Session(A, 5), false);
            await ExpectAsync(Session(A, 1, Other), false);
            await ExpectAsync(default, false);

            if (restored)
            {
                await ExpectAsync(Session(A, 6), true);
                Require(await CheckReaderAsync(reader, socket.Run, ct) == pid, "Restore не вернул тот же чистый reader backend.");
                Console.WriteLine("Durable session D1: new process in restored cluster confirms durable revocations, " +
                    "new admission only, expired/future denial, matching tenant/account and clean scope.");
                return 0;
            }

            await using var revoker = PersistentBookingMoveProof.Source(socket, "migo_session_probe_revoker", credentials[1]!);
            await using var owner = PersistentBookingMoveProof.Source(socket, "migo_bootstrap", credentials[2]!);
            await using var revoke = await revoker.OpenConnectionAsync(ct);
            await using var control = await owner.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(revoke, socket.Run, "migo_session_probe_revoker", ct);
            await PersistentBookingMoveProof.IdentityAsync(control, socket.Run, "migo_bootstrap", ct);
            Require(new[] { pid, revoke.ProcessID, control.ProcessID }.Distinct().Count() == 3,
                "Нужны раздельные reader, revoker и управляющий backend.");
            await ExpectDeniedSqlAsync(revoke, null, "SET ROLE migo_owner", "42501", ct);
            await ExpectDeniedSqlAsync(revoke, null, "SET ROLE migo_session_probe_reader", "42501", ct);

            // До актуального COMMIT отзыва чужая незавершённая tx не меняет снимок reader, затем тот же pool перечитывает.
            await using (var attempted = await revoke.BeginTransactionAsync(ct))
            {
                await BindAsync(revoke, attempted, B, ct);
                Require(await UpdateAsync(revoke, attempted, SessionId(5), bySession: true, ct) == 0,
                    "Revoker A вышел в B через произвольный tenant GUC.");
                await attempted.RollbackAsync(ct);
            }
            await ExpectAsync(Session(B, 5), true);

            await using (var remove = await revoke.BeginTransactionAsync(ct))
            {
                await BindAsync(revoke, remove, A, ct);
                Require(await UpdateAsync(revoke, remove, SessionId(1), bySession: true, ct) == 1,
                    "Ожидался один SQL revoke сессии A.");
                await ExpectAsync(Session(A, 1), true);
                await remove.CommitAsync(ct);
            }
            await ExpectAsync(Session(A, 1), false);
            await ExpectAsync(Session(A, 2), true);
            await ExpectAsync(Session(B, 5), true);

            await using (var denied = await revoke.BeginTransactionAsync(ct))
            {
                await BindAsync(revoke, denied, A, ct);
                await ExpectDeniedSqlAsync(revoke, denied,
                    "UPDATE migo_session_store.verified_session SET expires_at = pg_catalog.clock_timestamp() + interval '3 hours'",
                    "42501", ct);
                await denied.RollbackAsync(ct);
            }
            await using (var reopen = await revoke.BeginTransactionAsync(ct))
            {
                await BindAsync(revoke, reopen, A, ct);
                await ExpectDeniedSqlAsync(revoke, reopen, """
                    UPDATE migo_session_store.verified_session SET revoked_at=NULL
                    WHERE session_id='50000000-0000-0000-0000-000000000001'
                    """, "23514", ct);
                await reopen.RollbackAsync(ct);
            }

            await using (var remove = await revoke.BeginTransactionAsync(ct))
            {
                await BindAsync(revoke, remove, A, ct);
                Require(await UpdateAsync(revoke, remove, OriginalAdmission, bySession: false, ct) == 1,
                    "Ожидался один SQL revoke исходного допуска A.");
                await remove.CommitAsync(ct);
            }
            await ExpectAsync(Session(A, 2), false);
            await RegisterNewAdmissionAsync(control, ct);
            await ExpectAsync(Session(A, 1), false);
            await ExpectAsync(Session(A, 2), false);
            await ExpectAsync(Session(A, 6), true);
            await ExpectAsync(Session(B, 5), true);
            Require(await CheckReaderAsync(reader, socket.Run, ct) == pid,
                "После многократной проверки другой scope загрязнил тот же физический reader backend.");
            Console.WriteLine("Durable session D1: distinct scoped reader and revoker, real PostgreSQL clock, " +
                "fresh snapshot before/after revoke, foreign revoker denied, immutable scope/lifespan and no admission ABA.");
            return 0;

            async Task ExpectAsync(StandSessionSelection selection, bool allowed)
            {
                Require(await api.VerifyAsync(selection, ct) == (allowed ? SessionVerification.Current : SessionVerification.Unconfirmed),
                    "Не подтверждён текущий scoped результат сессии; сбой хранилища не считается отзывом.");
            }
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Durable session: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Durable session: {(error is ProofFailure failure ? failure.Message : error.GetType().Name)}.");
            return 1;
        }
    }

    private static StandSessionSelection Session(Guid tenant, int name, Guid? actor = null) =>
        new(SessionId(name), new(tenant, actor ?? Actor));
    private static Guid SessionId(int name) => Guid.Parse($"50000000-0000-0000-0000-{name:D12}");

    private static async Task<int> CheckReaderAsync(NpgsqlDataSource reader, string run, CancellationToken ct)
    {
        await using var c = await reader.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c, run, "migo_session_probe_reader", ct);
        await using var q = new NpgsqlCommand("""
            SELECT NULLIF(current_setting('migo.tenant_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.session_subject_id',true),'') IS NULL
               AND NOT EXISTS (SELECT FROM migo_session_store.verified_session)
               AND NOT EXISTS (SELECT FROM migo_session_store.membership_admission)
               AND row_security_active('migo_session_store.verified_session')
               AND row_security_active('migo_session_store.membership_admission')
               AND NOT has_schema_privilege('migo_catalog','USAGE')
               AND NOT has_table_privilege('migo_session_store.verified_session','SELECT,INSERT,UPDATE,DELETE,TRUNCATE')
               AND NOT has_any_column_privilege('migo_session_store.verified_session','INSERT,UPDATE')
            """, c);
        Require(await q.ExecuteScalarAsync(ct) is true, "Не подтверждены raw GUC и ACL/RLS после recheck.");
        return c.ProcessID;
    }

    private static async Task BindAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, CancellationToken ct)
    {
        await using var bind = new NpgsqlCommand("""
            SELECT set_config('migo.tenant_id',@tenant,true), set_config('migo.session_subject_id',@subject,true)
            """, c, tx);
        bind.Parameters.AddWithValue("tenant", tenant.ToString("D"));
        bind.Parameters.AddWithValue("subject", Actor.ToString("D"));
        await bind.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> UpdateAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, bool bySession, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(bySession
            ? "UPDATE migo_session_store.verified_session SET revoked_at=clock_timestamp() WHERE session_id=@id"
            : "UPDATE migo_session_store.membership_admission SET revoked_at=clock_timestamp() WHERE admission_id=@id", c, tx);
        q.Parameters.AddWithValue("id", id);
        return await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExpectDeniedSqlAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql,
        string expected, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(sql, c, tx);
        try
        {
            await q.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException error) when (error.SqlState == expected)
        {
            return;
        }
        throw new ProofFailure($"Не подтверждён ожидаемый SQLSTATE {expected} в границе revoker.");
    }

    private static async Task RegisterNewAdmissionAsync(NpgsqlConnection control, CancellationToken ct)
    {
        await using var tx = await control.BeginTransactionAsync(ct);
        await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE migo_owner", control, tx))
            await setRole.ExecuteNonQueryAsync(ct);
        await BindAsync(control, tx, A, ct);
        await using var admission = new NpgsqlCommand("""
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id)
            VALUES (@tenant,@account,@admission) RETURNING admitted_at
            """, control, tx);
        admission.Parameters.AddWithValue("tenant", A);
        admission.Parameters.AddWithValue("account", Actor);
        admission.Parameters.AddWithValue("admission", NewAdmission);
        if (await admission.ExecuteScalarAsync(ct) is not DateTime admittedAt)
            throw new ProofFailure("Не создана самостоятельная новая инкарнация.");
        await using var create = new NpgsqlCommand("""
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (@tenant,@account,@admission,@session,@start,@start+interval '1 hour')
            """, control, tx);
        create.Parameters.AddWithValue("tenant", A);
        create.Parameters.AddWithValue("account", Actor);
        create.Parameters.AddWithValue("admission", NewAdmission);
        create.Parameters.AddWithValue("session", SessionId(6));
        create.Parameters.AddWithValue("start", admittedAt);
        Require(await create.ExecuteNonQueryAsync(ct) == 1, "Не подготовлена новая сессия самостоятельной инкарнации.");
        await tx.CommitAsync(ct);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }
}
