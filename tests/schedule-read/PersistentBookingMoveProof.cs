using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static class PersistentBookingMoveProof
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Venue2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Account = Guid.Parse("30000000-0000-0000-0000-000000000006");
    private static readonly Guid Booking = Guid.Parse("40000000-0000-0000-0000-000000000006");
    private static readonly Guid SessionId = Guid.Parse("50000000-0000-0000-0000-000000000006");
    private static readonly Guid A1Old = Item(1);
    private static readonly Guid A1New = Item(2);
    private static readonly Guid A2Item = Item(3);
    private static readonly Guid B1Old = Item(4);
    private static readonly Guid B1New = Item(5);

    internal static async Task<int> RunAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var credentials = new string?[5];
        for (var i = 0; i < credentials.Length; i++)
        {
            credentials[i] = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(credentials[i]))
                return 2;
        }

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;
            await using var resolver = Source(socket, "migo_probe_resolver", credentials[0]!);
            // В одноразовой пробе отключён reset для доказательства чистого сырого GUC; не настройка runtime.
            await using var writer = Source(socket, "migo_c2_writer", credentials[1]!, proveNoReset: true);
            await using var revokeSourceA = Source(socket, "migo_c2_revoker_a", credentials[2]!);
            await using var revokeSourceB = Source(socket, "migo_c2_revoker_b", credentials[3]!);
            await using var admin = Source(socket, "migo_bootstrap", credentials[4]!, maxPool: 2);
            await using var observe = await admin.OpenConnectionAsync(ct);
            await using var block = await admin.OpenConnectionAsync(ct);
            await using var revokerA = await revokeSourceA.OpenConnectionAsync(ct);
            await using var revokerB = await revokeSourceB.OpenConnectionAsync(ct);
            await IdentityAsync(observe, socket.Run, "migo_bootstrap", ct);
            await IdentityAsync(block, socket.Run, "migo_bootstrap", ct);
            await IdentityAsync(revokerA, socket.Run, "migo_c2_revoker_a", ct);
            await IdentityAsync(revokerB, socket.Run, "migo_c2_revoker_b", ct);
            await CheckNarrowRevokerAsync(revokerA, ct);
            await CheckNarrowRevokerAsync(revokerB, ct);
            var pid = await CleanWriterAsync(writer, socket.Run, ct);
            Require(new[] { pid, observe.ProcessID, block.ProcessID, revokerA.ProcessID, revokerB.ProcessID }.Distinct().Count() == 5,
                "Нужны раздельные наблюдаемые backend.");
            var effects = new StandEfBookingCas();
            var move = new PostgresVenueBookingMove(resolver, writer, effects, VenueSessionAuthority.LegacyFixture);
            var a = Context("fixture-a", A);
            var b = Context("fixture-b", B);

            var a1Prior = await SnapshotAsync(observe, A, Venue1, ct);
            var a2Prior = await SnapshotAsync(observe, A, Venue2, ct);
            var bPrior = await SnapshotAsync(observe, B, Venue1, ct);
            Require(a1Prior.Item == A1Old && a2Prior.Item == A2Item && bPrior.Item == B1Old,
                "Не подтверждён начальный снимок C2.");
            await ExpectAsync(move, a, Venue2, A2Item, VenueBookingMovePhase.FirstAccessDenied, ct);
            await ExpectAsync(move, a with { RegisteredPublicId = "fixture-b" }, Venue1, B1New,
                VenueBookingMovePhase.NoAccess, ct);
            await ExpectAsync(move, a, Venue1, A2Item, VenueBookingMovePhase.RelationshipRejected, ct);
            await ExpectAsync(move, a, Venue1, B1New, VenueBookingMovePhase.RelationshipRejected, ct);
            Require(await SnapshotAsync(observe, A, Venue1, ct) == a1Prior &&
                    await SnapshotAsync(observe, A, Venue2, ct) == a2Prior &&
                    await SnapshotAsync(observe, B, Venue1, ct) == bPrior,
                "Отказ venue/FK изменил состояние или ревизию.");

            // GUC по произвольному B не повышает полномочия LOGIN A, даже при совпадающем известном аккаунте.
            await using (var denied = await revokerA.BeginTransactionAsync(ct))
            {
                Require(!await RevokeAsync(revokerA, denied, B, ct), "LOGIN A отозвал известного участника B через чужой GUC.");
                await using var noLock = new NpgsqlCommand("""
                    SELECT NOT EXISTS (SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                    """, revokerA, denied);
                Require(await noLock.ExecuteScalarAsync(ct) is true, "Чужая область дошла до advisory lock.");
                await denied.CommitAsync(ct);
            }
            Require(await MembershipAsync(observe, B, ct) && await SnapshotAsync(observe, B, Venue1, ct) == bPrior,
                "При отказе LOGIN A изменены полномочия, связь или ревизия B.");

            // Отзыв держит lock до COMMIT. Writer реально стоит на нём, а не делает догадку по final SELECT.
            await using (var revokeTx = await revokerA.BeginTransactionAsync(ct))
            {
                Require(await RevokeAsync(revokerA, revokeTx, A, ct), "Не выполнен ожидаемый отзыв A.");
                var pending = move.MoveObservedAsync(a, new(Venue1, Booking, A1New, 1, "c2-revoke-first"), ct).AsTask();
                await ObserveBlockedAsync(observe, pid, revokerA.ProcessID, WaitStage.RevokeFirst, pending, ct);
                await revokeTx.CommitAsync(ct);
                var result = await pending;
                Require(result is { Result.Status: VenueBookingMoveStatus.Unavailable, Phase: VenueBookingMovePhase.FirstAccessDenied },
                    "После COMMIT отзыва writer не отказал в первой свежей проверке до UPDATE.");
            }
            Require(await SnapshotAsync(observe, A, Venue1, ct) == a1Prior,
                "Отзыв первым не сохранил точный снимок и ревизию A.");
            Require(await CleanWriterAsync(writer, socket.Run, ct) == pid, "После отказа не переиспользован тот же backend.");

            // Writer уже прошёл advisory и проверку, но ждёт DML из-за отдельного блокирующего backend.
            await using (var held = await block.BeginTransactionAsync(ct))
            {
                await using (var lockBooking = new NpgsqlCommand("LOCK TABLE migo_c1_read.booking IN ACCESS EXCLUSIVE MODE", block, held))
                    await lockBooking.ExecuteNonQueryAsync(ct);
                var beforeWrite = effects.Started;
                var pendingWrite = move.MoveObservedAsync(b, new(Venue1, Booking, B1New, 1, "c2-write-first"), ct).AsTask();
                await ObserveBlockedAsync(observe, pid, block.ProcessID, WaitStage.WriterDml, pendingWrite, ct);
                Require(effects.Started == beforeWrite + 1, "Ожидается реальный EF ExecuteUpdate на заблокированном lease.");

                await using var revokeTx = await revokerB.BeginTransactionAsync(ct);
                var pendingRevoke = RevokeAsync(revokerB, revokeTx, B, ct);
                await ObserveBlockedAsync(observe, revokerB.ProcessID, pid, WaitStage.RevokeAfterWriter, pendingRevoke, ct);
                await held.CommitAsync(ct);
                var result = await pendingWrite;
                Require(result is { Result.Status: VenueBookingMoveStatus.Committed, Phase: VenueBookingMovePhase.Committed },
                    "Writer не завершил COMMIT, уже удерживая предкоммитную сериализацию.");
                Require(await pendingRevoke, "После COMMIT writer не завершено узкое действие отзыва.");

                // Обновление членства ещё не закоммичено, наблюдатель видит старые права, но уже результат записи.
                Require(await MembershipAsync(observe, B, ct), "Отзыв стал виден до своего COMMIT.");
                Require(await SnapshotAsync(observe, B, Venue1, ct) == (bPrior with { Item = B1New, Version = bPrior.Version + 1, BookingRevision = bPrior.BookingRevision + 1 }),
                    "Запись, выигравшая порядок, не создала ровно одно изменение и ревизию.");
                await revokeTx.CommitAsync(ct);
            }

            await RequireCleanRevokerAsync(revokerA, ct);
            await RequireCleanRevokerAsync(revokerB, ct);
            await ExpectAsync(move, b, Venue1, B1Old, VenueBookingMovePhase.FirstAccessDenied, ct);
            Require(!await MembershipAsync(observe, A, ct) && !await MembershipAsync(observe, B, ct) &&
                    await SnapshotAsync(observe, A, Venue1, ct) == a1Prior &&
                    await SnapshotAsync(observe, A, Venue2, ct) == a2Prior &&
                    await SnapshotAsync(observe, B, Venue1, ct) == (bPrior with { Item = B1New, Version = bPrior.Version + 1, BookingRevision = bPrior.BookingRevision + 1 }) &&
                    await CleanWriterAsync(writer, socket.Run, ct) == pid,
                "Окончательный снимок, ожидаемый отзыв или сырой GUC не подтверждены.");
            Console.WriteLine("Persistent move 105-05C2: real advisory waits, committed revoke wins A; " +
                "writer wins B then committed revoke denies follow-up; tenant-bound revoker, first auth denies before UPDATE, FK/venue, revision and clean same PID.");
            return 0;
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Persistent move: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      OperationCanceledException or TimeoutException)
        {
            Console.Error.WriteLine($"Persistent move: {(error is ProofFailure failure ? failure.Message : error.GetType().Name)}.");
            return 1;
        }
    }

    private static async Task ExpectAsync(PostgresVenueBookingMove move, VerifiedVenueCalendarContext context,
        Guid venue, Guid item, VenueBookingMovePhase phase, CancellationToken ct)
    {
        var result = await move.MoveObservedAsync(context, new(venue, Booking, item, 1, $"c2-probe-{item:N}"), ct);
        Require(result.Result.Status == VenueBookingMoveStatus.Unavailable && result.Phase == phase,
            "Отказ не произошёл на ожидаемой границе, generic timeout недостаточен.");
    }

    internal static async Task<bool> RevokeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, CancellationToken ct, Guid? account = null)
    {
        if (!await PostgresVenueAuthority.BindTenantAsync(c, tx, tenant, ct))
            return false;
        await using (var timeout = new NpgsqlCommand("SET LOCAL lock_timeout='2500ms'", c, tx))
            await timeout.ExecuteNonQueryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            /* migo-c2-revoke */
            SELECT migo_c2_control.revoke_current_membership(@account)
            """, c, tx);
        cmd.Parameters.AddWithValue("account", account ?? Account);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    private enum WaitStage { RevokeFirst, WriterDml, RevokeAfterWriter }

    private static async Task ObserveBlockedAsync(NpgsqlConnection observer, int waiter, int blocker,
        WaitStage stage, Task active, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        // На EF-пути проверяем настоящий lock DML на OID fixture, а не формат SQL или наличие комментария.
        await using var check = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT FROM pg_stat_activity a WHERE a.pid=@waiter AND @blocker=ANY(pg_blocking_pids(a.pid)) AND
                  CASE WHEN @writer_dml THEN EXISTS (
                    SELECT FROM pg_locks l WHERE l.pid=a.pid AND NOT l.granted AND l.locktype='relation'
                       AND l.relation='migo_c1_read.booking'::regclass AND l.mode='RowExclusiveLock'
                  ) ELSE a.query LIKE @prefix END
            )
            """, observer);
        check.Parameters.AddWithValue("waiter", waiter);
        check.Parameters.AddWithValue("blocker", blocker);
        check.Parameters.AddWithValue("prefix", stage == WaitStage.RevokeFirst ? "/* migo-c2-lock */%" : "/* migo-c2-revoke */%");
        check.Parameters.AddWithValue("writer_dml", stage == WaitStage.WriterDml);
        try
        {
            while (await check.ExecuteScalarAsync(limit.Token) is not true)
            {
                Require(!active.IsCompleted, $"Операция C2 завершилась до SQL-ожидания ({stage}).");
                await timer.WaitForNextTickAsync(limit.Token);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProofFailure($"Не наблюдалась точная SQL-блокировка C2 ({stage}).");
        }
    }

    private sealed record Snapshot(Guid Item, long Version, long BookingRevision, int State, DateTimeOffset Starts, DateTimeOffset Ends);
    private static async Task<Snapshot> SnapshotAsync(NpgsqlConnection observer, Guid tenant, Guid venue, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT b.item_id, v.data_revision, b.revision, b.state, b.starts_at, b.ends_at
            FROM migo_c1_read.booking b
            JOIN migo_c1_read.venue_calendar_projection v ON (v.tenant_id,v.venue_id)=(b.tenant_id,b.venue_id)
            WHERE b.tenant_id=@tenant AND b.venue_id=@venue AND b.id=@booking
            """, observer);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("venue", venue);
        cmd.Parameters.AddWithValue("booking", Booking);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        Require(await row.ReadAsync(ct), "Нет контрольной строки снимка.");
        var actual = new Snapshot(row.GetGuid(0), row.GetInt64(1), row.GetInt64(2), row.GetInt16(3),
            row.GetFieldValue<DateTimeOffset>(4), row.GetFieldValue<DateTimeOffset>(5));
        Require(!await row.ReadAsync(ct), "Снимок содержит повтор локального ID в той же области.");
        return actual;
    }

    private static async Task<bool> MembershipAsync(NpgsqlConnection observer, Guid tenant, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT active FROM migo_c1_read.membership WHERE tenant_id=@tenant AND account_id=@account
            """, observer);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("account", Account);
        var raw = await cmd.ExecuteScalarAsync(ct);
        Require(raw is bool, "Отзыв удалил строку вместо мягкой смены права.");
        return raw is true;
    }

    private static async Task CheckNarrowRevokerAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT NOT has_schema_privilege('migo_c1_read','USAGE') AND NOT has_schema_privilege('migo_c2_gate','USAGE')
               AND has_function_privilege('migo_c2_control.revoke_current_membership(uuid)','EXECUTE')
               AND NOT has_function_privilege('migo_c2_control.revoke_current_membership(uuid)','EXECUTE WITH GRANT OPTION')
               AND NOT has_any_column_privilege((SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                   WHERE n.nspname='migo_c1_read' AND c.relname='membership'),'SELECT,UPDATE')
               AND EXISTS (SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                   WHERE n.nspname='migo_c2_control' AND p.proname='revoke_current_membership'
                     AND p.prosecdef AND p.proconfig @> ARRAY['search_path=pg_catalog, pg_temp']
                     AND pg_get_userbyid(p.proowner)='migo_owner')
               AND NOT EXISTS (
                 SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                   CROSS JOIN LATERAL aclexplode(COALESCE(p.proacl,acldefault('f',p.proowner))) a
                 WHERE ((n.nspname='migo_c2_control' AND p.proname='revoke_current_membership') OR
                        (n.nspname='migo_c2_gate' AND p.proname='lock_current_tenant'))
                   AND a.grantee=0 AND a.privilege_type='EXECUTE')
               AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member=current_user::regrole)
               AND EXISTS (SELECT FROM pg_roles WHERE rolname=current_user AND NOT (rolsuper OR rolbypassrls))
            """, c);
        Require(await cmd.ExecuteScalarAsync(ct) is true, "Роль отзыва не изолирована от прямого DML.");
    }

    private static async Task RequireCleanRevokerAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT NULLIF(current_setting('migo.tenant_id',true),'') IS NULL
               AND NOT EXISTS (SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
            """, c);
        Require(await q.ExecuteScalarAsync(ct) is true, "После COMMIT у revoker остался LOCAL scope или advisory lock.");
    }

    internal static async Task<int> CleanWriterAsync(NpgsqlDataSource source, string run, CancellationToken ct)
    {
        await using var c = await source.OpenConnectionAsync(ct);
        await IdentityAsync(c, run, "migo_c2_writer", ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT NULLIF(current_setting('migo.tenant_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.c3_principal_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.c3_venue_id',true),'') IS NULL
               AND NOT EXISTS (SELECT FROM migo_c1_read.booking)
               AND NOT EXISTS (SELECT FROM migo_c3_receipt.move_receipt)
               AND NOT EXISTS (SELECT FROM migo_c7_effect.audit_transition)
               AND NOT EXISTS (SELECT FROM migo_c7_effect.outbox_event)
               AND row_security_active('migo_c1_read.booking') AND row_security_active('migo_c3_receipt.move_receipt')
               AND NOT has_table_privilege('migo_c3_receipt.move_receipt','UPDATE,DELETE,TRUNCATE')
               AND NOT has_any_column_privilege('migo_c3_receipt.move_receipt','UPDATE')
               AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member='migo_c2_writer'::regrole)
               AND EXISTS (SELECT FROM pg_roles WHERE rolname=current_user AND NOT (rolsuper OR rolbypassrls))
               AND NOT has_schema_privilege('migo_c2_control','USAGE')
               AND NOT has_table_privilege('migo_c1_read.booking','UPDATE,INSERT,DELETE,TRUNCATE')
               AND has_column_privilege('migo_c1_read.booking','item_id','UPDATE')
               AND NOT has_column_privilege('migo_c1_read.booking','venue_id','UPDATE')
               AND NOT has_any_column_privilege('migo_c1_read.membership','UPDATE')
               AND NOT has_any_column_privilege('migo_c1_read.venue_calendar_projection','UPDATE')
            """, c);
        Require(await cmd.ExecuteScalarAsync(ct) is true, "Writer ACL/RLS или пустой сырой GUC не подтверждены.");
        return c.ProcessID;
    }

    internal static async Task IdentityAsync(NpgsqlConnection c, string run, string role, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT current_database()='migo_stand' AND current_user=@role AND session_user=current_user
              AND current_setting('migo.stand_run',true)=@run
              AND current_setting('server_version_num')::int BETWEEN 180000 AND 189999
              AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL AND current_setting('listen_addresses')=''
            """, c);
        q.Parameters.AddWithValue("role", role);
        q.Parameters.AddWithValue("run", run);
        Require(await q.ExecuteScalarAsync(ct) is true, "Доступ только к проверенной одноразовой роли и кластеру PG18.");
    }

    internal static NpgsqlDataSource Source(StandSocket socket, string role, string password, bool proveNoReset = false,
        int maxPool = 1) => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
    {
        Host = socket.Path, Port = StandSocket.Port, Database = StandSocket.Database, Username = role, Password = password,
        SslMode = SslMode.Disable, IncludeErrorDetail = false, MaxPoolSize = maxPool, NoResetOnClose = proveNoReset,
        Multiplexing = false, Enlist = false, Timeout = 2, CommandTimeout = 4,
    }.ConnectionString);

    private static VerifiedVenueCalendarContext Context(string key, Guid tenant) =>
        new(key, new(SessionId, new(tenant, Account)));
    private static Guid Item(int n) => Guid.Parse($"60000000-0000-0000-0000-{n:D12}");
    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new ProofFailure(message);
    }
}
