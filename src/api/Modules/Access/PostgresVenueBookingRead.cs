using System.Data;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Api.Modules.Access;

// Вход от уже проверившего public route и идентичность серверного адаптера. Не DTO и не проверка cookie/токена.
internal readonly record struct VerifiedVenueCalendarContext(string RegisteredPublicId, StandSessionSelection Session);

// Наблюдение фазы только для внутренней пробы. Не сериализуется и не меняет внешнюю форму отказа.
internal enum PostgresReadPhase { NoFinalCheck, FinalMatched, FinalMissing, FinalRevisionChanged, InvalidProjection, StorageFailure }
internal readonly record struct ObservedBookingRead<T>(T Response, PostgresReadPhase Phase);

// Продолжение существует только внутри сервера. Курсор ядра знает назначение и данные,
// но не смену сессии, допуска или ревизии самого клуба.
internal sealed record VenueCalendarCursor(VerifiedVenueCalendarContext Context,
    PostgresVenueAuthority.Stamp Authority, BookingCursor Position);
internal readonly record struct VenueCalendarList(ScopedReadStatus Status, IReadOnlyList<BookingReadRow>? Rows = null,
    [property: System.Text.Json.Serialization.JsonIgnore] VenueCalendarCursor? Next = null);

// Внутреннее чтение календаря. Не регистрируется в DI, не принимает DSN и не выдаёт права.
internal sealed class PostgresVenueBookingRead(NpgsqlDataSource resolver, NpgsqlDataSource app, VenueSessionAuthority sessionAuthority)
{
    // Весь ограниченный набор проверяется до фильтра статуса и разбиения на страницы.
    // Составной ключ ограничивает и карточку, и список одной площадкой до LIMIT.
    private const string Keys = "SELECT b.tenant_id, b.venue_id, b.id, ";
    private const string Details = """
            CASE WHEN b.starts_at >= bounds.lo AND b.starts_at < bounds.hi THEN b.starts_at END,
            CASE WHEN b.ends_at >= bounds.lo AND b.ends_at < bounds.hi THEN b.ends_at END,
            b.state
        FROM migo_c1_read.booking AS b
        JOIN migo_c1_read.venue_calendar_projection AS v ON (v.tenant_id,v.venue_id) = (b.tenant_id,b.venue_id)
        CROSS JOIN (SELECT TIMESTAMPTZ '0001-01-01 00:00:00+00' AS lo,
                           TIMESTAMPTZ '9999-12-31 00:00:00+00' + INTERVAL '24 hours' AS hi) AS bounds
        """;
    private const string Scope = " WHERE b.tenant_id=@tenant AND b.venue_id=@venue AND v.data_revision=@revision";
    private const string Projection = Keys + "b.client_id, " + Details + Scope;
    private const string ClientProjection = Projection + " AND b.client_id=@profile";
    private const string CoachFields = Keys + "c.coach_id, " + Details;
    private const string CoachScope = Scope + " AND c.coach_id=@profile";
    private const string CoachProjection = CoachFields +
        " JOIN migo_d2_scope.booking_coach c ON (c.tenant_id,c.venue_id,c.id)=(b.tenant_id,b.venue_id,b.id)" +
        CoachScope;
    // В периоде начинаем с индекса календаря. По PK у каждой брони максимум одно назначение.
    // LIMIT 1 удерживает точечный поиск внутри LATERAL, общий лимит остаётся после фильтра периода.
    private const string CoachWindowProjection = CoachFields + " " + """
        CROSS JOIN LATERAL (
            SELECT coach_id FROM migo_d2_scope.booking_coach
            WHERE (tenant_id,venue_id,id)=(b.tenant_id,b.venue_id,b.id)
            LIMIT 1
        ) AS c
        """ + CoachScope;
    private const string Overlap = " AND b.starts_at < @until AND b.ends_at > @since LIMIT @take";
    internal const string WindowSql = "/* migo-d2-window */ " + Projection + Overlap;

    internal static string CoachSql(bool card, bool window) =>
        ProfileSql(window ? CoachWindowProjection : CoachProjection, card, window);

    private static string ProfileSql(string projection, bool card, bool window) =>
        projection + (card ? " AND b.id=@id LIMIT @take" : window ? Overlap : " LIMIT @take");

    internal async ValueTask<BookingObjectRead> ReadAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation) =>
        (await ReadObservedAsync(context, venue, booking, cancellation)).Response;

    internal ValueTask<ObservedBookingRead<BookingObjectRead>> ReadObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation) =>
        ReadCardAsync(context, venue, booking, BookingReadView.VenueCalendar, cancellation);

    internal async ValueTask<BookingObjectRead> ReadOwnAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation) =>
        (await ReadCardAsync(context, venue, booking, BookingReadView.ClientOwn, cancellation)).Response;

    internal async ValueTask<BookingObjectRead> ReadCoachAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, CancellationToken cancellation) =>
        (await ReadCardAsync(context, venue, booking, BookingReadView.CoachOwn, cancellation)).Response;

    private ValueTask<ObservedBookingRead<BookingObjectRead>> ReadCardAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, BookingReadView view, CancellationToken cancellation) =>
        ReadScopedAsync(context, venue, view, booking != Guid.Empty, null, new BookingObjectRead(ScopedReadStatus.Unavailable),
            (facts, selection, ct) => new ScopedBookingReader(facts).ReadObjectAsync(selection,
                view, booking, ct), cancellation);

    internal async ValueTask<VenueCalendarList> ReadListAsync(VerifiedVenueCalendarContext context, Guid venue,
        int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor, CancellationToken cancellation) =>
        (await ReadListObservedAsync(context, venue, null, pageSize, filter, cursor, cancellation)).Response;

    internal async ValueTask<VenueCalendarList> ReadWindowAsync(VerifiedVenueCalendarContext context, Guid venue,
        ScheduleWindow window, int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor, CancellationToken cancellation) =>
        (await ReadListObservedAsync(context, venue, window, pageSize, filter, cursor, cancellation)).Response;

    internal ValueTask<ObservedBookingRead<VenueCalendarList>> ReadListObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, ScheduleWindow? window, int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor,
        CancellationToken cancellation) =>
        ReadPageObservedAsync(context, venue, BookingReadView.VenueCalendar, window, pageSize, filter, cursor, cancellation);

    internal async ValueTask<VenueCalendarList> ReadOwnListAsync(VerifiedVenueCalendarContext context, Guid venue,
        int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor, CancellationToken cancellation) =>
        (await ReadOwnListObservedAsync(context, venue, null, pageSize, filter, cursor, cancellation)).Response;

    internal async ValueTask<VenueCalendarList> ReadOwnWindowAsync(VerifiedVenueCalendarContext context, Guid venue,
        ScheduleWindow window, int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor, CancellationToken cancellation) =>
        (await ReadOwnListObservedAsync(context, venue, window, pageSize, filter, cursor, cancellation)).Response;

    internal ValueTask<ObservedBookingRead<VenueCalendarList>> ReadOwnListObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, ScheduleWindow? window, int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor,
        CancellationToken cancellation) =>
        ReadPageObservedAsync(context, venue, BookingReadView.ClientOwn, window, pageSize, filter, cursor, cancellation);

    internal async ValueTask<VenueCalendarList> ReadCoachListAsync(VerifiedVenueCalendarContext context, Guid venue,
        int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor, CancellationToken cancellation) =>
        (await ReadCoachListObservedAsync(context, venue, null, pageSize, filter, cursor, cancellation)).Response;

    internal async ValueTask<VenueCalendarList> ReadCoachWindowAsync(VerifiedVenueCalendarContext context, Guid venue,
        ScheduleWindow window, int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor, CancellationToken cancellation) =>
        (await ReadCoachListObservedAsync(context, venue, window, pageSize, filter, cursor, cancellation)).Response;

    internal ValueTask<ObservedBookingRead<VenueCalendarList>> ReadCoachListObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, ScheduleWindow? window, int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor,
        CancellationToken cancellation) =>
        ReadPageObservedAsync(context, venue, BookingReadView.CoachOwn, window, pageSize, filter, cursor, cancellation);

    private ValueTask<ObservedBookingRead<VenueCalendarList>> ReadPageObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, BookingReadView view, ScheduleWindow? window, int pageSize, ReadBookingState? filter, VenueCalendarCursor? cursor,
        CancellationToken cancellation)
    {
        var valid = sessionAuthority == VenueSessionAuthority.Durable &&
            pageSize is >= 1 and <= ScopedBookingReader.MaxPage &&
            (window is null || ScopedBookingReader.ValidWindow(window.Value)) &&
            (cursor is null || cursor.Authority is not null && cursor.Context == context &&
                cursor.Position.View == view && cursor.Position.Window == window);
        var unavailable = new VenueCalendarList(ScopedReadStatus.Unavailable);
        return ReadScopedAsync(context, venue, view, valid, cursor?.Authority, unavailable, ReadPageAsync, cancellation);

        async ValueTask<VenueCalendarList> ReadPageAsync(TransactionFacts facts, BookingSelection selection, CancellationToken ct)
        {
            var reader = new ScopedBookingReader(facts);
            var result = (view, window) switch
            {
                (_, null) => await reader.ReadListAsync(selection, view, pageSize, filter, cursor?.Position, ct),
                (BookingReadView.CoachOwn, { } range) =>
                    await reader.ReadCoachWindowAsync(selection, range, pageSize, filter, cursor?.Position, ct),
                (BookingReadView.ClientOwn, { } range) =>
                    await reader.ReadOwnWindowAsync(selection, range, pageSize, filter, cursor?.Position, ct),
                (BookingReadView.VenueCalendar, { } range) =>
                    await reader.ReadWindowAsync(selection, range, pageSize, filter, cursor?.Position, ct),
                _ => new BookingListRead(ScopedReadStatus.Unavailable)
            };
            if (result is not { Status: ScopedReadStatus.Found, Page: { } page } ||
                facts.Phase != PostgresReadPhase.FinalMatched || facts.First is not { } stamp)
                return unavailable;
            return new(ScopedReadStatus.Found, page.Rows,
                page.Next is { } next ? new VenueCalendarCursor(context, stamp, next) : null);
        }
    }

    private async ValueTask<ObservedBookingRead<T>> ReadScopedAsync<T>(VerifiedVenueCalendarContext context, Guid venue,
        BookingReadView view, bool valid, PostgresVenueAuthority.Stamp? expected, T unavailable,
        Func<TransactionFacts, BookingSelection, CancellationToken, ValueTask<T>> read,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var session = context.Session;
        if (!valid || ReferenceEquals(resolver, app) || venue == Guid.Empty || !PostgresVenueAuthority.ValidContext(context) ||
            view is not (BookingReadView.VenueCalendar or BookingReadView.ClientOwn or BookingReadView.CoachOwn) ||
            view != BookingReadView.VenueCalendar && sessionAuthority != VenueSessionAuthority.Durable)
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
            if (view is BookingReadView.ClientOwn or BookingReadView.CoachOwn)
            {
                var id = session.SessionId.ToString("D");
                await using var bind = new NpgsqlCommand("SELECT pg_catalog.set_config('migo.d2_session_id', @id, true)", connection, tx);
                bind.Parameters.AddWithValue("id", id);
                if (await bind.ExecuteScalarAsync(ct) is not string bound || bound != id)
                    return Unavailable();
            }

            var selection = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, venue), session.Scope.AccountId);
            var facts = new TransactionFacts(connection, tx, selection, session.SessionId, sessionAuthority, view, expected);
            var result = await read(facts, selection, ct);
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

        ObservedBookingRead<T> Unavailable(PostgresReadPhase phase = PostgresReadPhase.NoFinalCheck) =>
            new(unavailable, phase);
    }

    // access-версия ядра — ревизия назначения; для карточки и списка сравниваем весь кортеж без свёртки.
    private sealed class TransactionFacts(NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSelection authorizedScope, Guid sessionId, VenueSessionAuthority authority,
        BookingReadView view, PostgresVenueAuthority.Stamp? expected) : IBookingReadFacts
    {
        internal PostgresVenueAuthority.Stamp? First { get; private set; }
        private bool checkedFirst;
        internal PostgresReadPhase Phase { get; private set; }

        public async ValueTask<BookingReadAuthority?> ReadAuthorityAsync(BookingSelection selection, CancellationToken ct)
        {
            if (selection != authorizedScope)
                return null;

            var observed = view == BookingReadView.VenueCalendar
                ? await PostgresVenueAuthority.ObserveAsync(connection, tx, selection, sessionId, authority, ct)
                : await PostgresVenueAuthority.ObserveProfileAsync(connection, tx, selection, sessionId, view, ct);
            if (!checkedFirst)
            {
                checkedFirst = true;
                if (expected is not null && expected != observed)
                    return null;
                First = observed;
            }
            else
            {
                Phase = observed is null ? PostgresReadPhase.FinalMissing :
                    observed != First ? PostgresReadPhase.FinalRevisionChanged : PostgresReadPhase.FinalMatched;
            }
            if (observed is null || observed != First)
                return null;
            return new(observed.RoleContext(selection), observed.Assignment(selection),
                ReadFreshness.Current, observed.Grant, observed.Data);
        }

        public async ValueTask<BookingReadBatch?> ReadBookingsAsync(BookingReadDemand demand, CancellationToken ct)
        {
            if (First is not { } stamp || demand.Selection != authorizedScope || demand.View != view ||
                stamp.View != view || (view != BookingReadView.VenueCalendar) != stamp.ProfileId.HasValue ||
                demand.AccessRevision != stamp.Grant || demand.DataRevision != stamp.Data ||
                (demand.BookingId is Guid id
                    ? id == Guid.Empty || demand.Take != 2 || demand.Window is not null
                    : authority != VenueSessionAuthority.Durable || demand.Take != ScopedBookingReader.ListTake))
                return null;

            // При переполнении отклоняется весь набор. Успешный набор сортирует ScopedBookingReader.
            var sql = view switch
            {
                BookingReadView.CoachOwn => CoachSql(demand.BookingId.HasValue, demand.Window.HasValue),
                BookingReadView.ClientOwn => ProfileSql(ClientProjection, demand.BookingId.HasValue, demand.Window.HasValue),
                BookingReadView.VenueCalendar when demand.BookingId.HasValue =>
                    "/* migo-c1-object */ " + Projection + " AND b.id=@id LIMIT @take",
                BookingReadView.VenueCalendar when demand.Window.HasValue => WindowSql,
                BookingReadView.VenueCalendar => "/* migo-d2-list */ " + Projection + " LIMIT @take",
                _ => throw new ArgumentOutOfRangeException(nameof(demand))
            };

            await using var command = new NpgsqlCommand(sql, connection, tx);
            PostgresVenueAuthority.AddScope(command, authorizedScope);
            if (stamp.ProfileId is Guid profile)
                command.Parameters.AddWithValue("profile", profile);
            if (demand.BookingId is Guid booking)
                command.Parameters.AddWithValue("id", booking);
            if (demand.Window is { } range)
            {
                command.Parameters.AddWithValue("since", range.Start.ToUniversalTime());
                command.Parameters.AddWithValue("until", range.End.ToUniversalTime());
            }
            command.Parameters.AddWithValue("revision", stamp.Data);
            command.Parameters.AddWithValue("take", demand.Take);
            var rows = new List<BookingReadFact>();
            await using var r = await command.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                // Допустимый для PostgreSQL timestamptz может не помещаться в CLR. Не скрываем строку фильтром.
                if (r.IsDBNull(3) || r.IsDBNull(4) || r.IsDBNull(5) ||
                    stamp.ProfileId is Guid owner && r.GetGuid(3) != owner)
                {
                    Phase = PostgresReadPhase.InvalidProjection;
                    return null;
                }
                // Ядро сравнивает субъектов. Преобразуем локальный ID только после сверки с явной связью.
                var related = stamp.ProfileId.HasValue ? authorizedScope.SubjectId : r.GetGuid(3);
                var coach = view == BookingReadView.CoachOwn;
                rows.Add(new(new(r.GetGuid(0), RoleScopeKind.Venue, r.GetGuid(1)), r.GetGuid(2),
                    coach ? null : related, coach ? related : null,
                    new(r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5)),
                    (ReadBookingState)r.GetInt16(6), ReadFreshness.Current));
            }
            return new(demand, ReadFreshness.Current, rows.AsReadOnly());
        }
    }
}
