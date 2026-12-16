using System.Data;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Api.Modules.Access;

// Вход от уже проверившего public route и идентичность серверного адаптера. Не DTO и не проверка cookie/токена.
internal readonly record struct VerifiedVenueCalendarContext(string RegisteredPublicId, StandSessionSelection Session);

// Наблюдение фазы только для внутренней пробы. Не сериализуется и не меняет внешнюю форму отказа.
internal enum PostgresReadPhase { NoFinalCheck, FinalMatched, FinalMissing, FinalRevisionChanged, InvalidProjection, StorageFailure }
internal readonly record struct ObservedBookingRead(BookingObjectRead Response, PostgresReadPhase Phase);

// Внутренний путь карточки календаря. Не регистрируется в DI, не принимает DSN и не выдаёт права.
internal sealed class PostgresVenueBookingRead(NpgsqlDataSource resolver, NpgsqlDataSource app)
{
    internal async ValueTask<BookingObjectRead> ReadAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation) =>
        (await ReadObservedAsync(context, venue, booking, cancellation)).Response;

    internal async ValueTask<ObservedBookingRead> ReadObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var session = context.Session;
        if (ReferenceEquals(resolver, app) || !ValidPublicId(context.RegisteredPublicId) || session.SessionId == Guid.Empty || !session.Scope.Valid ||
            venue == Guid.Empty || booking == Guid.Empty)
            return Unavailable();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        try
        {
            // Отдельный LOGIN: без прямого доступа к реестру и без клубного контекста.
            await using (var c = await resolver.OpenConnectionAsync(ct))
            await using (var route = new NpgsqlCommand("""
                SELECT migo_resolver_gate.resolve_tenant('public_id', '', '', @key)
                """, c))
            {
                route.Parameters.AddWithValue("key", context.RegisteredPublicId);
                if (await route.ExecuteScalarAsync(ct) is not Guid resolved || resolved != session.Scope.TenantId)
                    return Unavailable();
            }

            await using var connection = await app.OpenConnectionAsync(ct);
            // Вторая проверка видит коммиты других PostgreSQL сессий; не использовать RepeatableRead.
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
                await readOnly.ExecuteNonQueryAsync(ct);
            await using (var bind = new NpgsqlCommand("SELECT set_config('migo.tenant_id', @tenant, true)", connection, tx))
            {
                var requested = session.Scope.TenantId.ToString("D");
                bind.Parameters.AddWithValue("tenant", requested);
                if (await bind.ExecuteScalarAsync(ct) is not string value || value != requested)
                    return Unavailable();
            }

            var selection = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, venue), session.Scope.AccountId);
            var facts = new TransactionFacts(connection, tx, selection, session.SessionId);
            var result = await new ScopedBookingReader(facts).ReadObjectAsync(selection,
                BookingReadView.VenueCalendar, booking, ct);
            await tx.CommitAsync(ct);
            ct.ThrowIfCancellationRequested();
            return new(result, facts.Phase);
        }
        catch (NpgsqlException)
        {
            cancellation.ThrowIfCancellationRequested();
            return Unavailable(PostgresReadPhase.StorageFailure); // Ни SQLSTATE, ни ранее прочитанного материала.
        }
        catch (TimeoutException)
        {
            cancellation.ThrowIfCancellationRequested();
            return Unavailable(PostgresReadPhase.StorageFailure);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && ct.IsCancellationRequested)
        {
            return Unavailable(PostgresReadPhase.StorageFailure);
        }
    }

    private static ObservedBookingRead Unavailable(PostgresReadPhase phase = PostgresReadPhase.NoFinalCheck) =>
        new(new(ScopedReadStatus.Unavailable), phase);

    private static bool ValidPublicId(string? id) =>
        id is { Length: >= 1 and <= 80 } && id[0] != '-' && id[^1] != '-' &&
        id.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-');

    // access-версия API существующего ядра — ревизия назначения, но для карточки
    // сравниваем весь кортеж без свёртки/коллизий. Публичный курсор этим не поддерживается.
    private sealed record Stamp(long Tenant, long Membership, long Session, long Grant, long Data);

    private sealed class TransactionFacts(NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSelection authorizedScope, Guid sessionId) : IBookingReadFacts
    {
        private Stamp? first;
        private bool checkedFirst;
        internal PostgresReadPhase Phase { get; private set; }

        public async ValueTask<BookingReadAuthority?> ReadAuthorityAsync(BookingSelection selection, CancellationToken ct)
        {
            if (selection != authorizedScope)
                return null;

            // Одна выборка auth-фактов в statement snapshot, одно время PostgreSQL на весь запрос.
            await using var command = new NpgsqlCommand("""
                WITH observed AS MATERIALIZED (SELECT clock_timestamp() AS now)
                SELECT t.revision, m.revision, s.revision, g.revision, v.data_revision
                FROM migo_c1_read.session AS s
                JOIN migo_c1_read.tenant_state AS t ON t.tenant_id = s.tenant_id
                JOIN migo_c1_read.membership AS m ON (m.tenant_id,m.account_id) = (s.tenant_id,s.account_id)
                JOIN migo_c1_read.venue_grant AS g ON (g.tenant_id,g.account_id) = (m.tenant_id,m.account_id)
                JOIN migo_c1_read.venue_calendar_projection AS v ON (v.tenant_id,v.venue_id) = (g.tenant_id,g.venue_id)
                CROSS JOIN observed
                WHERE s.tenant_id=@tenant AND s.session_id=@session AND s.account_id=@subject AND g.venue_id=@venue
                  AND t.enabled AND m.active AND g.active AND s.revoked_at IS NULL
                  AND s.starts_at <= observed.now AND observed.now < s.expires_at
                """, connection, tx);
            AddScope(command);
            command.Parameters.AddWithValue("session", sessionId);
            await using var r = await command.ExecuteReaderAsync(ct);
            var observed = await r.ReadAsync(ct)
                ? new Stamp(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4))
                : null;
            if (observed is not null && await r.ReadAsync(ct))
                return null;

            if (!checkedFirst)
            {
                checkedFirst = true;
                first = observed;
            }
            else
            {
                Phase = observed is null ? PostgresReadPhase.FinalMissing :
                    observed != first ? PostgresReadPhase.FinalRevisionChanged : PostgresReadPhase.FinalMatched;
            }
            if (observed is null || observed != first)
                return null;
            return new(new(selection.Scope, selection.SubjectId, TenantActive: true),
                new(selection.Scope, selection.SubjectId, StandRole.VenueAdmin, Active: true),
                ReadFreshness.Current, observed.Grant, observed.Data);
        }

        public async ValueTask<BookingReadBatch?> ReadBookingsAsync(BookingReadDemand demand, CancellationToken ct)
        {
            if (first is not { } stamp || demand.Selection != authorizedScope || demand.View != BookingReadView.VenueCalendar ||
                demand.AccessRevision != stamp.Grant || demand.DataRevision != stamp.Data ||
                demand.BookingId is not Guid id || id == Guid.Empty || demand.Take != 2)
                return null;

            // RLS отделяет tenant даже без WHERE, а собственный запрос отсеивает площадку до LIMIT.
            await using var command = new NpgsqlCommand("""
                /* migo-c1-object */
                SELECT b.tenant_id, b.venue_id, b.id, b.client_id,
                    CASE WHEN b.starts_at >= bounds.lo AND b.starts_at < bounds.hi THEN b.starts_at END,
                    CASE WHEN b.ends_at >= bounds.lo AND b.ends_at < bounds.hi THEN b.ends_at END,
                    b.state
                FROM migo_c1_read.booking AS b
                JOIN migo_c1_read.venue_calendar_projection AS v ON (v.tenant_id,v.venue_id) = (b.tenant_id,b.venue_id)
                CROSS JOIN (SELECT TIMESTAMPTZ '0001-01-01 00:00:00+00' AS lo,
                                   TIMESTAMPTZ '9999-12-31 00:00:00+00' + INTERVAL '24 hours' AS hi) AS bounds
                WHERE b.tenant_id=@tenant AND b.venue_id=@venue AND b.id=@id AND v.data_revision=@revision
                LIMIT @take
                """, connection, tx);
            AddScope(command, includeSubject: false);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("revision", stamp.Data);
            command.Parameters.AddWithValue("take", demand.Take);
            var rows = new List<BookingReadFact>();
            await using var r = await command.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                // Допустимый для PostgreSQL timestamptz может не помещаться в CLR. Не скрываем строку фильтром.
                if (r.IsDBNull(4) || r.IsDBNull(5))
                {
                    Phase = PostgresReadPhase.InvalidProjection;
                    return null;
                }
                rows.Add(new(new(r.GetGuid(0), RoleScopeKind.Venue, r.GetGuid(1)), r.GetGuid(2), r.GetGuid(3), null,
                    new(r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5)),
                    (ReadBookingState)r.GetInt16(6), ReadFreshness.Current));
            }
            return new(demand, ReadFreshness.Current, rows.AsReadOnly());
        }

        private void AddScope(NpgsqlCommand command, bool includeSubject = true)
        {
            command.Parameters.AddWithValue("tenant", authorizedScope.Scope.TenantId);
            command.Parameters.AddWithValue("venue", authorizedScope.Scope.VenueId ?? throw new InvalidOperationException());
            if (includeSubject)
                command.Parameters.AddWithValue("subject", authorizedScope.SubjectId);
        }
    }
}
