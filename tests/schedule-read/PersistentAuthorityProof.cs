using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static class PersistentAuthorityProof
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Venue2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Subject1 = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Subject2 = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid Booking = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid Missing = Guid.Parse("40000000-0000-0000-0000-000000000002");
    private static readonly Guid UnsupportedTime = Guid.Parse("40000000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset Day = new(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);

    internal static async Task<int> RunAsync(string path, bool reopened)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var resolverPassword = await Console.In.ReadLineAsync();
        var readPassword = await Console.In.ReadLineAsync();
        var observerPassword = reopened ? null : await Console.In.ReadLineAsync();
        if (!StandSocket.IsPassword(resolverPassword) || !StandSocket.IsPassword(readPassword) ||
            (!reopened && !StandSocket.IsPassword(observerPassword)))
            return 2;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            await using var leftResolver = MakeSource(socket, "migo_probe_resolver", resolverPassword!, "c1-left-resolver");
            // Только второй одноразовый процесс: не позволяем Npgsql скрыть уборку LOCAL-контекста сбросом.
            await using var leftRead = MakeSource(socket, "migo_c1_reader", readPassword!, "c1-left-reader", noReset: reopened);
            await VerifyResolverAsync(leftResolver, socket.Run, ct);
            var leftPid = await VerifyCleanAsync(leftRead, socket.Run, ct);
            var left = new PostgresVenueBookingRead(leftResolver, leftRead, VenueSessionAuthority.LegacyFixture);

            if (reopened)
            {
                await DeniedAsync(left, Context("fixture-a", 1, A, Subject1), Venue1, Booking, ct);
                await FoundAsync(left, Context("fixture-a", 4, A, Subject2), Venue2, 12, ct);
                await FoundAsync(left, Context("fixture-b", 1, B, Subject1), Venue1, 14, ct);
                Require(await VerifyCleanAsync(leftRead, socket.Run, ct) == leftPid,
                    "После перезапуска не подтверждён чистый lease.");
                Console.WriteLine("Persistent read 105-05C1: second process confirms durable revocation, A2/B intact; " +
                    "raw GUC clean on reused backend without pool reset (fixture only).");
                return 0;
            }

            await using var rightResolver = MakeSource(socket, "migo_probe_resolver", resolverPassword!, "c1-right-resolver");
            await using var rightRead = MakeSource(socket, "migo_c1_reader", readPassword!, "c1-right-reader");
            await using var controlSource = MakeSource(socket, "migo_bootstrap", observerPassword!, "c1-test-control");
            await using var control = await controlSource.OpenConnectionAsync(ct);
            await VerifyResolverAsync(rightResolver, socket.Run, ct);
            var rightPid = await VerifyCleanAsync(rightRead, socket.Run, ct);
            Require(rightPid != leftPid && control.ProcessID != leftPid && control.ProcessID != rightPid &&
                    await VerifyControlAsync(control, socket.Run, ct), "Нужны раздельные пулы, backend и только одноразовый кластер.");
            var right = new PostgresVenueBookingRead(rightResolver, rightRead, VenueSessionAuthority.LegacyFixture);
            var a1 = Context("fixture-a", 1, A, Subject1);
            var a2 = Context("fixture-a", 4, A, Subject2);
            var b1 = Context("fixture-b", 1, B, Subject1);
            await FoundAsync(left, a1, Venue1, 10, ct);
            await FoundAsync(left, b1, Venue1, 14, ct);
            Require(await left.ReadListAsync(b1, Venue1, 1, null, null, ct) is
                    { Status: ScopedReadStatus.Unavailable, Rows: null, Next: null },
                "Доступ к карточке через LegacyFixture не должен открывать список D2.");
            var day = new DateTimeOffset(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
            Require(await left.ReadWindowAsync(b1, Venue1, new(day, day.AddDays(1)), 1, null, null, ct) is
                    { Status: ScopedReadStatus.Unavailable, Rows: null, Next: null },
                "Доступ к карточке через LegacyFixture не должен открывать окно календаря D2.");
            await FoundAsync(right, a2, Venue2, 12, ct);
            await FoundAsync(right, a1, Venue1, 10, ct);
            await DeniedAsync(left, a1, Venue2, Booking, ct);
            await DeniedAsync(left, a1, Venue1, Missing, ct);
            var invalid = await left.ReadObservedAsync(a1, Venue1, UnsupportedTime, ct);
            Require(invalid.Phase == PostgresReadPhase.InvalidProjection &&
                invalid.Response.Status == ScopedReadStatus.Unavailable && invalid.Response.Row is null,
                "Запись вне диапазона времени CLR не отклонена на этапе отображения.");
            await DeniedAsync(left, a1 with { RegisteredPublicId = "fixture-b" }, Venue1, Booking, ct);
            foreach (var route in new[] { "fixture-disabled", "fixture-conflict", "fixture-unknown", "fixture-a " })
                await DeniedAsync(left, a1 with { RegisteredPublicId = route }, Venue1, Booking, ct);
            await DeniedAsync(left, Context("fixture-a", 1, A, Subject2), Venue1, Booking, ct);
            await DeniedAsync(left, Context("fixture-a", 2, A, Subject1), Venue1, Booking, ct);
            await DeniedAsync(left, Context("fixture-a", 3, A, Subject1), Venue1, Booking, ct);
            await DeniedAsync(left, Context("fixture-a", 9, A, Subject1), Venue1, Booking, ct);

            // До этого оба экземпляра видели одну и ту же строку. Блокировка останавливает
            // второй SQL карточки только после положительной первой авторизации, а не внешний resolve.
            await DuringBlockedReadAsync(control, left, a1, leftPid, """
                UPDATE migo_c1_read.booking SET starts_at=starts_at+interval '1 hour', ends_at=ends_at+interval '1 hour'
                WHERE tenant_id=@tenant AND venue_id=@venue AND id=@booking
                """, rows: 1, PostgresReadPhase.FinalRevisionChanged, ct);
            await FoundAsync(left, a1, Venue1, 11, ct);
            await FoundAsync(right, a1, Venue1, 11, ct);

            // Даже когда флаг снова true до повторной проверки, tuple версий обнаруживает смену полномочий.
            await DuringBlockedReadAsync(control, left, a1, leftPid, """
                UPDATE migo_c1_read.membership SET active=false WHERE tenant_id=@tenant AND account_id=@subject;
                UPDATE migo_c1_read.membership SET active=true WHERE tenant_id=@tenant AND account_id=@subject
                """, rows: 2, PostgresReadPhase.FinalRevisionChanged, ct);
            await FoundAsync(right, a1, Venue1, 11, ct);

            await DuringBlockedReadAsync(control, left, a1, leftPid, """
                UPDATE migo_c1_read.membership SET active=false WHERE tenant_id=@tenant AND account_id=@subject
                """, rows: 1, PostgresReadPhase.FinalMissing, ct);
            await DeniedAsync(left, a1, Venue1, Booking, ct);
            await DeniedAsync(right, a1, Venue1, Booking, ct);
            await FoundAsync(left, a2, Venue2, 12, ct);
            await FoundAsync(right, b1, Venue1, 14, ct);
            Require(await VerifyCleanAsync(leftRead, socket.Run, ct) == leftPid &&
                    await VerifyCleanAsync(rightRead, socket.Run, ct) == rightPid,
                "Чистые исходные backend не переиспользованы.");
            Console.WriteLine("Persistent read 105-05C1: exact resolver, read-only ACL/RLS, two pools and separate writer; " +
                "final SQL observed data revision, membership ABA, revocation; out-of-range time denied.");
            return 0;
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Persistent read: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Persistent read: {(error is ProofFailure failure ? failure.Message : error.GetType().Name)}.");
            return 1;
        }
    }

    private static async Task DuringBlockedReadAsync(NpgsqlConnection writer, PostgresVenueBookingRead api,
        VerifiedVenueCalendarContext context, int readerPid, string mutation, int rows, PostgresReadPhase expectedPhase, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        var bounded = limit.Token;
        await using var tx = await writer.BeginTransactionAsync(bounded);
        await using (var hold = new NpgsqlCommand("LOCK TABLE migo_c1_read.booking IN ACCESS EXCLUSIVE MODE", writer, tx))
            await hold.ExecuteNonQueryAsync(bounded);

        var reading = api.ReadObservedAsync(context, Venue1, Booking, bounded).AsTask();
        try
        {
            // Наблюдаем настоящий lock wait на запросе данных, не симулируем гонку задержкой.
            await using var wait = new NpgsqlCommand("""
                SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid=@reader AND usename='migo_c1_reader'
                    AND @writer=ANY(pg_blocking_pids(pid)) AND query LIKE '/* migo-c1-object */%')
                """, writer, tx);
            wait.Parameters.AddWithValue("writer", writer.ProcessID);
            wait.Parameters.AddWithValue("reader", readerPid);
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(18));
            await using var refresh = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", writer, tx);
            while (true)
            {
                await refresh.ExecuteNonQueryAsync(bounded);
                if (await wait.ExecuteScalarAsync(bounded) is true)
                    break;
                Require(!reading.IsCompleted, "Карточка завершилась до наблюдаемой блокировки между auth-проверками.");
                await poll.WaitForNextTickAsync(bounded);
            }

            await using var change = new NpgsqlCommand(mutation, writer, tx);
            change.Parameters.AddWithValue("tenant", A);
            change.Parameters.AddWithValue("venue", Venue1);
            change.Parameters.AddWithValue("subject", Subject1);
            change.Parameters.AddWithValue("booking", Booking);
            Require(await change.ExecuteNonQueryAsync(bounded) == rows, "Неверный объём контрольного изменения.");
            await tx.CommitAsync(bounded);
            var result = await reading;
            Require(result.Response.Status == ScopedReadStatus.Unavailable && result.Response.Row is null &&
                    result.Phase == expectedPhase,
                "Не подтверждена причина отказа финальной auth-проверки, например запрос мог истечь.");
        }
        finally
        {
            if (!reading.IsCompleted)
            {
                limit.Cancel();
                try { await reading; }
                catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            }
        }
    }

    private static async Task FoundAsync(PostgresVenueBookingRead api, VerifiedVenueCalendarContext context,
        Guid venue, int hour, CancellationToken ct)
    {
        var result = await api.ReadAsync(context, venue, Booking, ct);
        Require(result.Status == ScopedReadStatus.Found && result.Row ==
            new BookingReadRow(Booking, new(Day.AddHours(hour), Day.AddHours(hour + 1)), ReadBookingState.Confirmed),
            "Нет ожидаемой карточки или неверная проекция времени/состояния.");
    }

    private static async Task DeniedAsync(PostgresVenueBookingRead api, VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken ct)
    {
        var result = await api.ReadAsync(context, venue, booking, ct);
        Require(result.Status == ScopedReadStatus.Unavailable && result.Row is null,
            "Неподтверждённый маршрут, сессия или область вернули данные.");
    }

    private static async Task VerifyResolverAsync(NpgsqlDataSource source, string run, CancellationToken ct)
    {
        await using var c = await source.OpenConnectionAsync(ct);
        await using var q = new NpgsqlCommand("""
            SELECT current_database() = 'migo_stand' AND current_user = 'migo_probe_resolver'
              AND session_user = current_user AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL
              AND current_setting('migo.stand_run', true) = @run
              AND NOT has_schema_privilege('migo_c1_read','USAGE')
              AND NOT has_schema_privilege('migo_resolver_private','USAGE')
              AND has_function_privilege('migo_resolver_gate.resolve_tenant(text,text,text,text)','EXECUTE')
            """, c);
        q.Parameters.AddWithValue("run", run);
        Require(await q.ExecuteScalarAsync(ct) is true, "Resolver не подтверждён как узкий LOGIN на частном сокете.");
    }

    private static async Task<int> VerifyCleanAsync(NpgsqlDataSource source, string run, CancellationToken ct)
    {
        await using var c = await source.OpenConnectionAsync(ct);
        await using var q = new NpgsqlCommand("""
            SELECT pg_backend_pid(), current_database() = 'migo_stand' AND session_user = 'migo_c1_reader'
              AND session_user=current_user AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL
              AND current_setting('migo.stand_run', true) = @run
              AND current_setting('server_version_num')::integer BETWEEN 180000 AND 189999
              AND current_setting('listen_addresses') = ''
              AND EXISTS (SELECT FROM pg_roles WHERE rolname=current_user AND NOT (rolsuper OR rolbypassrls))
              AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member='migo_c1_reader'::regrole)
              AND NOT has_schema_privilege('migo_c1_read','CREATE')
              AND NOT has_schema_privilege('migo_resolver_gate','USAGE')
              AND NOT has_table_privilege('migo_c1_read.booking','INSERT,UPDATE,DELETE,TRUNCATE')
              AND row_security_active('migo_c1_read.booking') AND row_security_active('migo_c1_read.session')
              AND NULLIF(current_setting('migo.tenant_id',true),'') IS NULL
              AND NOT EXISTS (SELECT FROM migo_c1_read.booking)
              AND NOT EXISTS (SELECT FROM migo_c1_read.session)
            """, c);
        q.Parameters.AddWithValue("run", run);
        await using var row = await q.ExecuteReaderAsync(ct);
        Require(await row.ReadAsync(ct) && !row.IsDBNull(1) && row.GetBoolean(1) && row.GetInt32(0) == c.ProcessID,
            "Не подтверждены чистый tenant, ACL/RLS или LOGIN чтения.");
        return row.GetInt32(0);
    }

    private static async Task<bool> VerifyControlAsync(NpgsqlConnection c, string run, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT current_database()='migo_stand' AND session_user='migo_bootstrap' AND current_user=session_user
              AND current_setting('migo.stand_run',true)=@run
              AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL AND current_setting('listen_addresses')=''
            """, c);
        q.Parameters.AddWithValue("run", run);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static NpgsqlDataSource MakeSource(StandSocket socket, string role, string password, string application, bool noReset = false) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
        {
            Host = socket.Path, Port = StandSocket.Port, Database = StandSocket.Database, Username = role,
            Password = password, SslMode = SslMode.Disable, IncludeErrorDetail = false, MaxPoolSize = 1,
            NoResetOnClose = noReset, Multiplexing = false, Enlist = false, Timeout = 2, CommandTimeout = 3,
            ApplicationName = application,
        }.ConnectionString);

    private static VerifiedVenueCalendarContext Context(string route, int session, Guid tenant, Guid subject) =>
        new(route, new(Guid.Parse($"50000000-0000-0000-0000-{session:D12}"), new(tenant, subject)));

    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new ProofFailure(message);
    }
}
