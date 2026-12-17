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
internal sealed class PostgresVenueBookingRead(NpgsqlDataSource resolver, NpgsqlDataSource app, VenueSessionAuthority sessionAuthority)
{
    internal async ValueTask<BookingObjectRead> ReadAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation) =>
        (await ReadObservedAsync(context, venue, booking, cancellation)).Response;

    internal async ValueTask<ObservedBookingRead> ReadObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var session = context.Session;
        if (ReferenceEquals(resolver, app) || !PostgresVenueAuthority.Valid(context, venue, booking))
            return Unavailable();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return Unavailable();

            await using var connection = await app.OpenConnectionAsync(ct);
            // Вторая проверка видит коммиты других PostgreSQL сессий; не использовать RepeatableRead.
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
                await readOnly.ExecuteNonQueryAsync(ct);
            if (!await PostgresVenueAuthority.BindAccessScopeAsync(connection, tx, session.Scope, sessionAuthority, ct))
                return Unavailable();

            var selection = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, venue), session.Scope.AccountId);
            var facts = new TransactionFacts(connection, tx, selection, session.SessionId, sessionAuthority);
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

    // access-версия ядра — ревизия назначения; в карточке сравниваем весь кортеж без свёртки.
    private sealed class TransactionFacts(NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSelection authorizedScope, Guid sessionId, VenueSessionAuthority authority) : IBookingReadFacts
    {
        private PostgresVenueAuthority.Stamp? first;
        private bool checkedFirst;
        internal PostgresReadPhase Phase { get; private set; }

        public async ValueTask<BookingReadAuthority?> ReadAuthorityAsync(BookingSelection selection, CancellationToken ct)
        {
            if (selection != authorizedScope)
                return null;

            var observed = await PostgresVenueAuthority.ObserveAsync(connection, tx, selection, sessionId, authority, ct);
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
            return new(observed.RoleContext(selection), observed.Assignment(selection),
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
            PostgresVenueAuthority.AddScope(command, authorizedScope);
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
    }
}
