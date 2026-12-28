using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

// Доказывает только чтение ядром API; приложение не запускается, HTTP и записи нет.
internal sealed partial class BookingRlsReadProof(NpgsqlDataSource source, string run)
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Venue2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Subject = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid Member = Guid.Parse("30000000-0000-0000-0000-000000000008");
    private static readonly Guid Common = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid AOnly = Guid.Parse("40000000-0000-0000-0000-000000000002");
    private static readonly Guid BOnly = Guid.Parse("40000000-0000-0000-0000-000000000003");
    private static readonly Guid A2Only = Guid.Parse("41000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Start = new(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly RoleScope A1 = new(A, RoleScopeKind.Venue, Venue1);
    private static readonly RoleScope A2 = new(A, RoleScopeKind.Venue, Venue2);
    private static readonly RoleScope B1 = new(B, RoleScopeKind.Venue, Venue1);
    private static readonly StandSessionSelection SessionA1 = Session(1, A);
    private static readonly StandSessionSelection SessionA2 = Session(2, A);
    private static readonly StandSessionSelection SessionB1 = Session(3, B);
    private static readonly StandSessionSelection SessionRevokedBefore = Session(4, A);
    private static readonly StandSessionSelection SessionExpires = Session(5, B);
    private static readonly StandSessionSelection SessionRoleRevoked = Session(6, A);
    private static readonly StandSessionSelection MemberSessionA = Session(7, A, Member);
    private static readonly StandSessionSelection MemberSessionB = Session(8, B, Member);
    private static readonly StandSessionSelection[] Sessions =
        [SessionA1, SessionA2, SessionB1, SessionRevokedBefore, SessionExpires, SessionRoleRevoked,
            MemberSessionA, MemberSessionB];

    private readonly FixedClock clock = new(Start.AddHours(7));
    private readonly Dictionary<Guid, RoleAssignment> grants = new()
    {
        [SessionA1.SessionId] = Grant(A1),
        [SessionA2.SessionId] = Grant(A2),
        [SessionB1.SessionId] = Grant(B1),
        [SessionRevokedBefore.SessionId] = Grant(A1),
        [SessionExpires.SessionId] = Grant(B1),
        [SessionRoleRevoked.SessionId] = Grant(A1),
        [MemberSessionA.SessionId] = Grant(A2, Member),
        [MemberSessionB.SessionId] = Grant(B1, Member),
    };
    private readonly HashSet<string> transactionIds = [];
    private int? physicalBackend;

    internal static async Task<int> RunAsync(string path, bool withTransport)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected ||
            await Console.In.ReadLineAsync() is not { } password || !StandSocket.IsPassword(password))
        {
            Console.Error.WriteLine("Booking RLS read: нужен частный сокет стенда и одноразовый app пароль через stdin.");
            return 2;
        }

        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = socket.Path, Port = StandSocket.Port, Database = StandSocket.Database,
            Username = "migo_api", Password = password, SslMode = SslMode.Disable,
            Pooling = true, MaxPoolSize = 1, NoResetOnClose = false, Multiplexing = false,
            Enlist = false, Timeout = 2, CommandTimeout = 3, IncludeErrorDetail = false,
        };
        try
        {
            await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(withTransport ? 30 : 15));
            var probe = new BookingRlsReadProof(source, socket.Run);
            await probe.RunCasesAsync(deadline.Token);
            if (withTransport)
                await probe.RunTransportAsync(deadline.Token);
            return 0;
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Booking RLS read: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine(error is ProofFailure failure ? failure.Message :
                $"Booking RLS read: {error.GetType().Name}.");
            return 1;
        }
    }

    private async Task RunCasesAsync(CancellationToken ct)
    {
        var identity = new StandIdentityBoundary(clock,
            Sessions.Select(session => new StandSessionFact(session, Start.AddHours(6), Start.AddHours(8))),
            [new(A, Subject), new(B, Subject), new(A, Member), new(B, Member)], []);
        var a = new[] { Row(Common, 10), Row(AOnly, 11) };
        var b = new[] { Row(Common, 14), Row(BOnly, 15) };

        // Один и тот же локальный venue и booking в двух клубах, но разная строка и время.
        await CheckAsync(identity, SessionA1, A1, ct, expected: a, rowsRead: 2);
        await CheckAsync(identity, SessionA1, A1, ct, unsupportedWindow: true);
        await CheckAsync(identity, SessionB1, B1, ct, expected: b, rowsRead: 2, end: End.Rollback);
        await CheckAsync(identity, SessionA1, A1, ct, id: Common, expected: [a[0]], rowsRead: 1);
        await CheckAsync(identity, SessionB1, B1, ct, id: Common, expected: [b[0]], rowsRead: 1);
        await CheckAsync(identity, SessionA2, A2, ct, id: A2Only, expected: [Row(A2Only, 8)], rowsRead: 1);

        await CheckAsync(identity, null, A1, ct);                  // Нет серверной сессии.
        await CheckAsync(identity, SessionA1, B1, ct, id: Common); // Локальный ID совпадает, клуб не тот.
        await CheckAsync(identity, SessionA1, A2, ct);            // Чужая площадка того же клуба.
        await CheckAsync(identity, SessionA1, A1, ct, id: A2Only, rowsRead: 0); // Известен ID чужой площадки.
        await CheckAsync(identity, SessionA1, A1, ct, id: BOnly, rowsRead: 0);  // Известен ID чужого клуба.

        // Сначала SELECT действительно отработал, затем сервер PG перевёл транзакцию в abort.
        await CheckAsync(identity, SessionA1, A1, ct, rowsRead: 2, end: End.SqlFault);
        await CheckAsync(identity, SessionB1, B1, ct, expected: b, rowsRead: 2);
        await CheckAsync(identity, SessionA1, A1, ct, expected: a, rowsRead: 2);

        await CheckAsync(identity, SessionRevokedBefore, A1, ct, expected: a, rowsRead: 2);
        identity.RevokeSession(SessionRevokedBefore.SessionId);
        await CheckAsync(identity, SessionRevokedBefore, A1, ct);
        await CheckAsync(identity, SessionA1, A1, ct, rowsRead: 2,
            afterRows: () => identity.RevokeSession(SessionA1.SessionId));
        await CheckAsync(identity, SessionA1, A1, ct);
        await CheckAsync(identity, SessionRoleRevoked, A1, ct, rowsRead: 2,
            afterRows: () => grants.Remove(SessionRoleRevoked.SessionId));
        Require(identity.IsSessionCurrent(SessionRoleRevoked), "Отзыв назначения не должен отзывать тестовую сессию.");
        await CheckAsync(identity, SessionRoleRevoked, A1, ct);
        await CheckAsync(identity, SessionB1, B1, ct, expected: b, rowsRead: 2);
        // Отзываем членство A, не инвалидируя отдельную сессию/назначение того же аккаунта в B.
        await CheckAsync(identity, MemberSessionA, A2, ct, id: A2Only, expected: [Row(A2Only, 8)], rowsRead: 1);
        await CheckAsync(identity, MemberSessionA, A2, ct, id: A2Only, rowsRead: 1,
            afterRows: () => identity.RevokeMembership(MemberSessionA.Scope));
        await CheckAsync(identity, MemberSessionA, A2, ct, id: A2Only);
        await CheckAsync(identity, MemberSessionB, B1, ct, expected: b, rowsRead: 2);

        await CheckAsync(identity, SessionExpires, B1, ct, expected: b, rowsRead: 2);
        clock.Now = Start.AddHours(8);
        await CheckAsync(identity, SessionExpires, B1, ct);
        Console.WriteLine("Booking RLS read 105-05B1: app LOGIN and one backend after commit, rollback and SQL error; " +
            "A1/A2/B1 exact, no context denies, session/role/membership revocation checked; B stays available.");
    }

    private enum End { Commit, Rollback, SqlFault }

    private async Task CheckAsync(StandIdentityBoundary identity, StandSessionSelection? session, RoleScope requested,
        CancellationToken ct, Guid? id = null, BookingReadRow[]? expected = null, int? rowsRead = null,
        End end = End.Commit, Action? afterRows = null, bool unsupportedWindow = false)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await RequireCleanAsync(connection, ct);
        // Любой запрос имеет один Npgsql lease и read-only транзакцию. Ошибочная транзакция не переиспользуется.
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            await using var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx);
            await mode.ExecuteNonQueryAsync(ct);
            var facts = new FixtureFacts(connection, tx, identity, grants, session,
                physicalBackend ?? throw new ProofFailure("Не подтверждён физический backend."),
                transactionIds, afterRows, end == End.SqlFault);
            var reader = new ScopedBookingReader(facts);
            var selection = new BookingSelection(requested, session?.Scope.AccountId ?? Subject);
            BookingReadRow[]? actual = null;
            if (end == End.SqlFault)
            {
                try
                {
                    _ = await reader.ReadListAsync(selection, BookingReadView.VenueCalendar, 2, null, null, ct);
                    throw new ProofFailure("Ожидалась ошибка SQL без результата ядра API.");
                }
                catch (PostgresException error) when (error.SqlState == "22012")
                {
                    // Намеренно читать после abort нельзя. Dispose откатывает текущую попытку.
                }
            }
            else
            {
                if (id is { } objectId)
                {
                    var response = await reader.ReadObjectAsync(selection, BookingReadView.VenueCalendar, objectId, ct);
                    Require((response.Status == ScopedReadStatus.Found) == response.Row.HasValue,
                        "Несогласован ответ карточки.");
                    actual = response.Row is { } row ? [row] : null;
                }
                else
                {
                    var response = unsupportedWindow
                        ? await reader.ReadWindowAsync(selection, new(Start, Start.AddDays(1)), 2, null, null, ct)
                        : await reader.ReadListAsync(selection, BookingReadView.VenueCalendar, 2, null, null, ct);
                    Require((response.Status == ScopedReadStatus.Found) == (response.Page is not null) &&
                            response.Page?.Next is null, "Несогласован ответ списка.");
                    actual = response.Page?.Rows.ToArray();
                }

                if (end == End.Commit)
                    await tx.CommitAsync(ct);
                else
                    await tx.RollbackAsync(ct);
            }

            Require(expected is null ? actual is null : actual is not null && actual.SequenceEqual(expected),
                "Ядро вернуло неверную карточку/страницу либо не отказало.");
            // Ноль прочитанных строк и отсутствие запроса — разные исходы.
            Require(facts.BookingReads == (rowsRead.HasValue ? 1 : 0) && facts.LastRows == rowsRead &&
                    facts.AuthorityReads == (rowsRead.HasValue && end != End.SqlFault ? 2 : 1),
                "Не доказан порядок свежей авторизации и фактического SQL.");
        }
        // До возврата соединения в пул: GUC пуст после COMMIT, явного rollback и abort+Dispose.
        await RequireCleanAsync(connection, ct);
    }

    private async Task RequireCleanAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT pg_backend_pid(), current_database() = 'migo_stand'
                AND current_user = 'migo_api' AND session_user = current_user
                AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls))
                AND current_setting('migo.stand_run', true) = @run
                AND inet_client_addr() IS NULL AND inet_server_addr() IS NULL
                AND current_setting('listen_addresses') = ''
                AND current_setting('server_version_num')::integer BETWEEN 180000 AND 189999,
                row_security_active('booking_read_probe.booking')
                AND EXISTS (SELECT FROM pg_class
                    WHERE oid = 'booking_read_probe.booking'::regclass AND relrowsecurity AND relforcerowsecurity
                      AND pg_get_userbyid(relowner) = 'migo_owner')
                AND NOT has_table_privilege('booking_read_probe.booking', 'INSERT,UPDATE,DELETE,TRUNCATE')
                AND migo_catalog.tenant_scope() IS NULL
                AND NOT EXISTS (SELECT FROM migo_catalog.venue)
                AND NOT EXISTS (SELECT FROM booking_read_probe.booking)
            """, connection);
        command.Parameters.AddWithValue("run", run);
        await using var row = await command.ExecuteReaderAsync(ct);
        Require(await row.ReadAsync(ct) && !row.IsDBNull(1) && row.GetBoolean(1) && row.GetBoolean(2),
            "Кластер/роль/транспорт не одноразовые или строки/запись доступны без области.");
        var pid = row.GetInt32(0);
        Require(pid > 0 && pid == connection.ProcessID && (physicalBackend is null || physicalBackend == pid),
            "Не доказан один и тот же физический backend после возврата логических соединений.");
        physicalBackend = pid;
    }

    private static RoleAssignment Grant(RoleScope scope, Guid? account = null) =>
        new(scope, account ?? Subject, StandRole.VenueAdmin, true);
    private static BookingReadRow Row(Guid id, int hour) =>
        new(id, new(Start.AddHours(hour), Start.AddHours(hour + 1)), ReadBookingState.Confirmed);
    private static StandSessionSelection Session(int id, Guid tenant, Guid? account = null) =>
        new(new Guid(id, 0, 0, new byte[8]), new(tenant, account ?? Subject));
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ReadContext(DbContextOptions<ReadContext> options) : DbContext(options);
    // Один тип snapshot для EF SQL и raw. Отдельно сверяются backend и XID, а не только данные выдачи.
    private sealed record QueryRow
    {
        public Guid Tenant { get; init; }
        public Guid Venue { get; init; }
        public Guid Id { get; init; }
        public DateTimeOffset StartsAt { get; init; }
        public DateTimeOffset EndsAt { get; init; }
        public int Backend { get; init; }
        public string Xid { get; init; } = "";
    }

    private sealed class FixtureFacts(NpgsqlConnection connection, NpgsqlTransaction tx,
        StandIdentityBoundary identity, IReadOnlyDictionary<Guid, RoleAssignment> grants,
        StandSessionSelection? session, int expectedBackend, ISet<string> transactions,
        Action? afterRows, bool fault, bool verifyEf = false) : IBookingReadFacts
    {
        // Данные фикстуры неизменяемы, назначение и сессия перечитываются при каждом обращении.
        private BookingReadAuthority? lastAuthority;
        internal int AuthorityReads { get; private set; }
        internal int BookingReads { get; private set; }
        internal int? LastRows { get; private set; }
        internal bool MatchedEfAndRaw { get; private set; }

        public ValueTask<BookingReadAuthority?> ReadAuthorityAsync(BookingSelection selection, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            AuthorityReads++;
            lastAuthority = session is { } verified && identity.IsSessionCurrent(verified) &&
                grants.TryGetValue(verified.SessionId, out var grant) && grant.Active &&
                grant.SubjectId == verified.Scope.AccountId && grant.Scope.TenantId == verified.Scope.TenantId &&
                selection == new BookingSelection(grant.Scope, verified.Scope.AccountId)
                ? new(new(grant.Scope, verified.Scope.AccountId, TenantActive: true),
                    grant, ReadFreshness.Current, AccessRevision: 1, DataRevision: 1)
                : null;
            return ValueTask.FromResult(lastAuthority);
        }

        public async ValueTask<BookingReadBatch?> ReadBookingsAsync(BookingReadDemand demand, CancellationToken ct)
        {
            // Не доверяем параметрам снаружи: tenant и venue берём из уже проверенной области назначения.
            // B1 не поддерживает периоды. Отказ до SQL вместо чтения всего календаря.
            if (lastAuthority is not { } allow || demand.Window is not null ||
                allow.Context.Scope != demand.Selection.Scope || allow.Context.SubjectId != demand.Selection.SubjectId ||
                demand.View != BookingReadView.VenueCalendar || demand.AccessRevision != allow.AccessRevision ||
                demand.DataRevision != allow.DataRevision || demand.Take is < 1 or > 257 ||
                allow.Context.Scope.VenueId is not Guid venue)
                return null;

            BookingReads++;
            var scope = allow.Context.Scope;
            var tenant = scope.TenantId;
            await using (var bind = new NpgsqlCommand(
                "SELECT set_config('migo.tenant_id', @tenant, true)", connection, tx))
            {
                var tenantText = tenant.ToString("D");
                bind.Parameters.AddWithValue("tenant", tenantText);
                Require(await bind.ExecuteScalarAsync(ct) is string actual && actual == tenantText,
                    "Отказ установки локальной области в текущей транзакции.");
            }

            string xid;
            // Намеренно без SQL-предиката tenant/venue: доказываем независимость RLS от фильтра адаптера.
            await using (var measure = new NpgsqlCommand("""
                SELECT pg_backend_pid(), pg_current_xact_id()::text,
                    count(*)::integer, count(*) FILTER (WHERE tenant_id <> @tenant)::integer
                FROM booking_read_probe.booking
                """, connection, tx))
            {
                measure.Parameters.AddWithValue("tenant", tenant);
                await using var row = await measure.ExecuteReaderAsync(ct);
                Require(await row.ReadAsync(ct) && row.GetInt32(0) == expectedBackend &&
                        row.GetInt32(2) == (tenant == A ? 260 : 2) && row.GetInt32(3) == 0,
                    "RLS без фильтра выдал чужие строки или использован другой backend.");
                xid = row.GetString(1);
                Require(transactions.Add(xid), "Повторно использована та же транзакция.");
            }

            const string sql = """
                SELECT tenant_id AS "Tenant", venue_id AS "Venue", id AS "Id", starts_at AS "StartsAt",
                       ends_at AS "EndsAt", pg_backend_pid() AS "Backend", pg_current_xact_id()::text AS "Xid"
                FROM booking_read_probe.booking
                WHERE tenant_id = @tenant AND venue_id = @venue AND (NOT @one OR id = @id)
                ORDER BY starts_at, id
                LIMIT @take
                """;
            NpgsqlParameter[] Parameters() =>
                [new("tenant", tenant), new("venue", venue), new("one", demand.BookingId.HasValue),
                 new("id", demand.BookingId ?? Guid.Empty), new("take", demand.Take)];
            var raw = new List<QueryRow>();
            await using (var command = new NpgsqlCommand(sql, connection, tx))
            {
                command.Parameters.AddRange(Parameters());
                await using var values = await command.ExecuteReaderAsync(ct);
                while (await values.ReadAsync(ct))
                    raw.Add(new() { Tenant = values.GetGuid(0), Venue = values.GetGuid(1), Id = values.GetGuid(2),
                        StartsAt = values.GetFieldValue<DateTimeOffset>(3), EndsAt = values.GetFieldValue<DateTimeOffset>(4),
                        Backend = values.GetInt32(5), Xid = values.GetString(6) });
            }
            Require(raw.All(row => row.Backend == expectedBackend && row.Xid == xid),
                "Raw SQL не использовал транзакцию установки области.");

            if (verifyEf)
            {
                // Новый контекст на попытку, без tracking и без отдельного подключения EF.
                await using var ef = new ReadContext(new DbContextOptionsBuilder<ReadContext>()
                    .UseNpgsql(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);
                await ef.Database.UseTransactionAsync(tx, ct);
                Require(ReferenceEquals(ef.Database.GetDbConnection(), connection) &&
                        ReferenceEquals(ef.Database.CurrentTransaction?.GetDbTransaction(), tx),
                    "EF использовал другой lease или транзакцию.");
                var efRows = await ef.Database.SqlQueryRaw<QueryRow>(sql, Parameters()).ToListAsync(ct);
                Require(raw.SequenceEqual(efRows) && !ef.ChangeTracker.Entries().Any(),
                    "EF/raw разошлись по строкам, backend/XID либо EF сохранил сущность.");
                MatchedEfAndRaw = true;
            }

            var rows = raw.Select(row => new BookingReadFact(new(row.Tenant, RoleScopeKind.Venue, row.Venue),
                row.Id, Subject, null, new(row.StartsAt, row.EndsAt),
                ReadBookingState.Confirmed, ReadFreshness.Current)).ToList();
            LastRows = rows.Count;
            afterRows?.Invoke(); // Не кешируем уже прочитанный материал после отзыва на повторной проверке.
            if (fault)
            {
                await using var inject = new NpgsqlCommand("SELECT 1 / 0", connection, tx);
                await inject.ExecuteNonQueryAsync(ct);
            }

            return new(demand, ReadFreshness.Current, rows.AsReadOnly());
        }
    }
}
