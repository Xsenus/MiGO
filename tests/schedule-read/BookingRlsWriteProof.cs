using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

// Только синтетическое UPDATE связи в собственной схеме. Ни маршрутов, ни продуктового доступа.
internal sealed class BookingRlsWriteProof(NpgsqlDataSource source, string run)
{
    private static readonly Guid ClubA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid ClubB = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Venue2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Subject = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly RoleScope A1 = new(ClubA, RoleScopeKind.Venue, Venue1);
    private static readonly RoleScope A2 = new(ClubA, RoleScopeKind.Venue, Venue2);
    private static readonly RoleScope B1 = new(ClubB, RoleScopeKind.Venue, Venue1);
    private static readonly StandSessionSelection AdminA = Session(1, ClubA);
    private static readonly StandSessionSelection AdminB = Session(2, ClubB);
    private static readonly StandSessionSelection NoMove = Session(3, ClubA);
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 8, 0, 0, TimeSpan.Zero);

    private readonly StandIdentityBoundary identity = new(new FixtureClock(),
        new[] { AdminA, AdminB, NoMove }.Select(s => new StandSessionFact(s, Now.AddHours(-1), Now.AddHours(1))),
        [new(ClubA, Subject), new(ClubB, Subject)], []);
    private readonly IReadOnlyDictionary<Guid, RoleAssignment> assignments = new Dictionary<Guid, RoleAssignment>
    {
        [AdminA.SessionId] = new(A1, Subject, StandRole.VenueAdmin, true, StandPermit.MoveVenueBooking),
        [AdminB.SessionId] = new(B1, Subject, StandRole.VenueAdmin, true, StandPermit.MoveVenueBooking),
        [NoMove.SessionId] = new(A1, Subject, StandRole.VenueAdmin, true),
    };
    private int? backend;
    private int scopedAttempts;

    internal static async Task<int> RunAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected ||
            await Console.In.ReadLineAsync() is not { } password || !StandSocket.IsPassword(password))
        {
            Console.Error.WriteLine("Booking RLS write: нужен частный сокет и одноразовый пароль fixture-ролей через stdin.");
            return 2;
        }

        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = socket.Path, Port = StandSocket.Port, Database = StandSocket.Database,
            Username = "migo_b3_writer", Password = password, SslMode = SslMode.Disable,
            Pooling = true, MaxPoolSize = 1, Multiplexing = false, Enlist = false,
            NoResetOnClose = false, Timeout = 2, CommandTimeout = 3, IncludeErrorDetail = false,
        };
        try
        {
            await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await new BookingRlsWriteProof(source, socket.Run).RunCasesAsync(deadline.Token);
            return 0;
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Booking RLS write: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine(error is ProofFailure failure ? failure.Message :
                $"Booking RLS write: {error.GetType().Name}.");
            return 1;
        }
    }

    private async Task RunCasesAsync(CancellationToken ct)
    {
        var initialA = new[] { new Booking(A1, 1, 1), new Booking(A1, 2, 1), new Booking(A2, 1, 3) };
        var initialB = new[] { new Booking(B1, 1, 1), new Booking(B1, 2, 4) };
        await RequireStateAsync(ClubA, initialA, ct);
        await RequireStateAsync(ClubB, initialB, ct);

        // Идентичность/площадка и отдельный permit нужны до установки контекста и предметной записи.
        await OnLeaseAsync(async c =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            var before = scopedAttempts;
            Require(await TryMoveAsync(c, tx, null, A1, 1, 2, ct) is null &&
                    await TryMoveAsync(c, tx, AdminA, B1, 1, 4, ct) is null &&
                    await TryMoveAsync(c, tx, AdminA, A2, 1, 3, ct) is null &&
                    await TryMoveAsync(c, tx, NoMove, A1, 1, 2, ct) is null &&
                    scopedAttempts == before, "Запрещённая сессия, площадка или отсутствие permit дошли до UPDATE.");
            await tx.RollbackAsync(ct);
        }, ct);

        // Независимое ограничение PG под тем же LOGIN и без прикладного фильтра разрешений.
        await OnLeaseAsync(async c =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            Require(await UpdateFixtureAsync(c, tx, A1, 1, 2, ct) == 0, "UPDATE без области обошёл RLS.");
            await SetScopeAsync(c, tx, "invalid", ct);
            Require(await UpdateFixtureAsync(c, tx, A1, 1, 2, ct) == 0, "Неверная область не блокирует UPDATE.");
            await SetScopeAsync(c, tx, ClubA.ToString("D"), ct);
            Require(await UpdateFixtureAsync(c, tx, B1, 1, 4, ct) == 0, "UPDATE чужого tenant обошёл RLS.");
            await tx.RollbackAsync(ct);
        }, ct);
        await RequireStateAsync(ClubA, initialA, ct);
        await RequireStateAsync(ClubB, initialB, ct);

        await OnLeaseAsync(async c =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            Require(await TryMoveAsync(c, tx, AdminA, A1, 1, 2, ct) == 1, "Своя разрешённая запись не выполнена.");
            await tx.CommitAsync(ct);
        }, ct);
        var committedA = new[] { new Booking(A1, 1, 2), new Booking(A1, 2, 1), new Booking(A2, 1, 3) };
        await RequireStateAsync(ClubA, committedA, ct);
        await RequireStateAsync(ClubB, initialB, ct);

        await OnLeaseAsync(async c =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            Require(await TryMoveAsync(c, tx, AdminA, A1, 1, 1, ct) == 1, "ROLLBACK не получил пробную запись.");
            await tx.RollbackAsync(ct);
        }, ct);
        await RequireStateAsync(ClubA, committedA, ct);

        // Обе ссылки реально существуют, но одна в чужой площадке, другая в чужом клубе.
        foreach (var foreignItem in new[] { 3, 4 })
        {
            await OnLeaseAsync(async c =>
            {
                await using var tx = await c.BeginTransactionAsync(ct);
                Require(await TryMoveAsync(c, tx, AdminA, A1, 2, 2, ct) == 1,
                    "Не доказана первая запись внутри будущей отменённой транзакции.");
                try
                {
                    _ = await TryMoveAsync(c, tx, AdminA, A1, 1, foreignItem, ct);
                    throw new ProofFailure("Составная FK приняла чужую связь.");
                }
                catch (PostgresException e) when (e.SqlState == "23503" && e.ConstraintName == "fk_b3_booking_item")
                {
                    // PostgreSQL прервал транзакцию; Dispose откатывает в том числе первый успешный UPDATE.
                }
            }, ct);
            await RequireStateAsync(ClubA, committedA, ct);
            await RequireStateAsync(ClubB, initialB, ct);
        }

        await OnLeaseAsync(async c =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            Require(await TryMoveAsync(c, tx, AdminB, B1, 1, 4, ct) == 1,
                "Независимое разрешённое изменение B после ошибки A не прошло.");
            await tx.CommitAsync(ct);
        }, ct);
        await RequireStateAsync(ClubB, [new(B1, 1, 4), new(B1, 2, 4)], ct);
        await RequireStateAsync(ClubA, committedA, ct);
        Require(scopedAttempts == 7, "Не совпало число прикладных попыток UPDATE.");
        Console.WriteLine("Booking RLS write 105-05B3: one restricted LOGIN/backend, own COMMIT and explicit rollback; " +
            "app permit/venue deny before UPDATE, SQL RLS 0, named FK 23503 twice; no partial rows, B still writes.");
    }

    private async Task<int?> TryMoveAsync(NpgsqlConnection c, NpgsqlTransaction tx, StandSessionSelection? session,
        RoleScope requested, int bookingId, int itemId, CancellationToken ct)
    {
        if (session is not { } verified || !identity.IsSessionCurrent(verified) ||
            !assignments.TryGetValue(verified.SessionId, out var grant) ||
            grant.SubjectId != verified.Scope.AccountId || grant.Scope.TenantId != verified.Scope.TenantId ||
            grant.Scope != requested || !StandRolePolicy.Allows(new RoleContext(grant.Scope, verified.Scope.AccountId, true),
                grant, StandAction.MoveVenueBooking, new RoleTarget(grant.Scope, Destination: grant.Scope)))
            return null;

        // Запрошенные поля не создают область, SQL использует tenant/venue авторизованного назначения.
        await SetScopeAsync(c, tx, grant.Scope.TenantId.ToString("D"), ct);
        scopedAttempts++;
        return await UpdateFixtureAsync(c, tx, grant.Scope, bookingId, itemId, ct);
    }

    private static async Task<int> UpdateFixtureAsync(NpgsqlConnection c, NpgsqlTransaction tx, RoleScope scope,
        int bookingId, int itemId, CancellationToken ct)
    {
        await using var sql = new NpgsqlCommand("""
            UPDATE booking_write_probe.booking SET item_id = @new_item
            WHERE tenant_id = @tenant AND venue_id = @venue AND id = @booking
            """, c, tx);
        sql.Parameters.AddWithValue("tenant", scope.TenantId);
        sql.Parameters.AddWithValue("venue", scope.VenueId ?? throw new ProofFailure("Не задано место записи."));
        sql.Parameters.AddWithValue("booking", bookingId);
        sql.Parameters.AddWithValue("new_item", itemId);
        return await sql.ExecuteNonQueryAsync(ct);
    }

    private static async Task SetScopeAsync(NpgsqlConnection c, NpgsqlTransaction tx, string value, CancellationToken ct)
    {
        await using var sql = new NpgsqlCommand("SELECT set_config('migo.b3_tenant_id', @value, true)", c, tx);
        sql.Parameters.AddWithValue("value", value);
        Require(await sql.ExecuteScalarAsync(ct) is string actual && actual == value,
            "Не установлен локальный контекст текущей транзакции.");
    }

    private Task RequireStateAsync(Guid tenant, Booking[] expected, CancellationToken ct) =>
        OnLeaseAsync(async c =>
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            await SetScopeAsync(c, tx, tenant.ToString("D"), ct);
            var rows = new List<Booking>();
            // Без WHERE по tenant: RLS сама обязана ограничить чтение. Объектную область проверяет приложение.
            await using (var sql = new NpgsqlCommand("""
                SELECT tenant_id, venue_id, id, item_id FROM booking_write_probe.booking ORDER BY tenant_id, venue_id, id
                """, c, tx))
            await using (var data = await sql.ExecuteReaderAsync(ct))
            {
                while (await data.ReadAsync(ct))
                    rows.Add(new(new(data.GetGuid(0), RoleScopeKind.Venue, data.GetGuid(1)),
                        data.GetInt32(2), data.GetInt32(3)));
            }
            Require(rows.SequenceEqual(expected), "Неверный полный снимок связей после COMMIT/rollback или отказа.");
            await tx.CommitAsync(ct);
        }, ct);

    private async Task OnLeaseAsync(Func<NpgsqlConnection, Task> action, CancellationToken ct)
    {
        await using var c = await source.OpenConnectionAsync(ct);
        await RequireCleanAsync(c, ct);
        await action(c);
        // До выхода из аренды, а не только после сброса пула: ошибка и COMMIT не оставили tenant.
        await RequireCleanAsync(c, ct);
    }

    private async Task RequireCleanAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var sql = new NpgsqlCommand("""
            SELECT pg_backend_pid(), current_database() = 'migo_stand'
              AND session_user = 'migo_b3_writer' AND current_user = session_user
              AND current_setting('migo.stand_run', true) = @run
              AND inet_client_addr() IS NULL AND inet_server_addr() IS NULL
              AND current_setting('listen_addresses') = ''
              AND current_setting('server_version_num')::integer BETWEEN 180000 AND 189999
              AND EXISTS (SELECT FROM pg_roles WHERE rolname = current_user
                          AND rolcanlogin AND NOT (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole
                                                   OR rolreplication OR rolinherit))
              AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = 'migo_b3_writer'::regrole)
              AND NOT has_database_privilege('migo_stand', 'CREATE,TEMPORARY')
              AND NOT has_schema_privilege('migo_catalog', 'USAGE')
              AND NOT has_schema_privilege('booking_write_probe', 'CREATE')
              AND NOT has_schema_privilege('migo_api', 'booking_write_probe', 'USAGE')
              AND NOT has_table_privilege('migo_api', 'booking_write_probe.booking', 'SELECT,UPDATE')
              AND NOT has_table_privilege('booking_write_probe.item', 'SELECT,UPDATE')
              AND NOT has_table_privilege('booking_write_probe.booking', 'INSERT,UPDATE,DELETE,TRUNCATE')
              AND has_column_privilege('booking_write_probe.booking', 'item_id', 'UPDATE')
              AND NOT has_column_privilege('booking_write_probe.booking', 'tenant_id', 'UPDATE')
              AND NOT has_column_privilege('booking_write_probe.booking', 'venue_id', 'UPDATE')
              AND NOT has_column_privilege('booking_write_probe.booking', 'id', 'UPDATE')
              AND row_security_active('booking_write_probe.booking')
              AND EXISTS (SELECT FROM pg_class WHERE oid = 'booking_write_probe.booking'::regclass
                            AND relrowsecurity AND relforcerowsecurity AND pg_get_userbyid(relowner) = 'migo_owner')
              AND booking_write_probe.tenant_scope() IS NULL
              AND NOT EXISTS (SELECT FROM booking_write_probe.booking)
            """, c);
        sql.Parameters.AddWithValue("run", run);
        await using var data = await sql.ExecuteReaderAsync(ct);
        Require(await data.ReadAsync(ct) && !data.IsDBNull(1) && data.GetBoolean(1),
            "Не подтверждены транспорт, ограниченные права, FORCE RLS или чистая область.");
        var pid = data.GetInt32(0);
        Require(pid == c.ProcessID && pid > 0 && (backend is null || backend == pid),
            "Вместо повторного использования физической сессии получен другой backend.");
        backend = pid;
    }

    private static StandSessionSelection Session(int id, Guid tenant) =>
        new(new Guid(id, 0, 0, new byte[8]), new(tenant, Subject));
    private sealed record Booking(RoleScope Scope, int Id, int Item);
    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static void Require(bool ok, string message)
    {
        if (!ok)
            throw new ProofFailure(message);
    }
}
