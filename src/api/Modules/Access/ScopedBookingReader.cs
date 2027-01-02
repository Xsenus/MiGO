using System.Text.Json.Serialization;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Access;

internal enum BookingReadView { Unknown, ClientOwn, CoachOwn, VenueCalendar }
internal enum ReadFreshness { Unknown, Current, Stale }
internal enum ReadBookingState { Unknown, Held, Confirmed, Cancelled }
internal enum ScopedReadStatus { Unavailable, Found }

internal readonly record struct BookingSelection(RoleScope Scope, Guid SubjectId)
{
    internal bool Valid => Scope.Valid && Scope.Kind == RoleScopeKind.Venue && SubjectId != Guid.Empty;
}

internal sealed record BookingReadAuthority(RoleContext Context, RoleAssignment Assignment, ReadFreshness Freshness,
    long AccessRevision, long DataRevision);

internal readonly record struct BookingReadDemand(BookingSelection Selection, BookingReadView View,
    long AccessRevision, long DataRevision, Guid? BookingId, int Take, ScheduleWindow? Window);

// Тренерская проекция не требует доступа к идентификатору клиента.
internal sealed record BookingReadFact(RoleScope Scope, Guid Id, Guid? ClientId, Guid? CoachId, ScheduleWindow Window,
    ReadBookingState State, ReadFreshness Freshness, bool Deleted = false);

internal sealed record BookingReadBatch(BookingReadDemand Demand, ReadFreshness Freshness, IReadOnlyList<BookingReadFact> Rows);

internal interface IBookingReadFacts
{
    // Только доверенный источник: свежий авторизационный срез и ревизия данных этой области.
    ValueTask<BookingReadAuthority?> ReadAuthorityAsync(BookingSelection selection, CancellationToken cancellation);

    // Область, связь с субъектом и пересечение с окном ограничивают запрос до Take, включая маркер переполнения.
    // Нельзя подтверждать Current для кеша, другого запроса или усечённой выборки с неизвестным остатком.
    ValueTask<BookingReadBatch?> ReadBookingsAsync(BookingReadDemand demand, CancellationToken cancellation);
}

internal readonly record struct BookingReadRow(Guid Id, ScheduleWindow Window, ReadBookingState State);
internal readonly record struct BookingCursor(BookingSelection Selection, BookingReadView View, long AccessRevision,
    long DataRevision, ReadBookingState? Filter, DateTimeOffset AfterStart, Guid AfterId, ScheduleWindow? Window);
// Курсор используют только доверенные внутренние вызовы; он не часть JSON страницы.
internal sealed record BookingReadPage(IReadOnlyList<BookingReadRow> Rows, [property: JsonIgnore] BookingCursor? Next);
internal readonly record struct BookingObjectRead(ScopedReadStatus Status, BookingReadRow? Row = null);
internal readonly record struct BookingListRead(ScopedReadStatus Status, BookingReadPage? Page = null);

internal sealed class ScopedBookingReader(IBookingReadFacts facts)
{
    internal const int MaxPage = 50;
    private const int MaxCandidates = 256;
    internal const int ListTake = MaxCandidates + 1;

    internal async ValueTask<BookingObjectRead> ReadObjectAsync(BookingSelection? selection, BookingReadView view,
        Guid id, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (id == Guid.Empty)
            return new(ScopedReadStatus.Unavailable);

        var result = await FetchAsync(selection, view, id, null, null, null, cancellation);
        return result?.Rows is { Length: 1 } rows
            ? new(ScopedReadStatus.Found, rows[0])
            : new(ScopedReadStatus.Unavailable);
    }

    internal ValueTask<BookingListRead> ReadListAsync(BookingSelection? selection, BookingReadView view,
        int pageSize, ReadBookingState? filter, BookingCursor? cursor, CancellationToken cancellation) =>
        ReadPageAsync(selection, view, null, pageSize, filter, cursor, cancellation);

    internal ValueTask<BookingListRead> ReadWindowAsync(BookingSelection? selection, ScheduleWindow window,
        int pageSize, ReadBookingState? filter, BookingCursor? cursor, CancellationToken cancellation) =>
        ReadPageAsync(selection, BookingReadView.VenueCalendar, window, pageSize, filter, cursor, cancellation);

    internal ValueTask<BookingListRead> ReadOwnWindowAsync(BookingSelection? selection, ScheduleWindow window,
        int pageSize, ReadBookingState? filter, BookingCursor? cursor, CancellationToken cancellation) =>
        ReadPageAsync(selection, BookingReadView.ClientOwn, window, pageSize, filter, cursor, cancellation);

    internal ValueTask<BookingListRead> ReadCoachWindowAsync(BookingSelection? selection, ScheduleWindow window,
        int pageSize, ReadBookingState? filter, BookingCursor? cursor, CancellationToken cancellation) =>
        ReadPageAsync(selection, BookingReadView.CoachOwn, window, pageSize, filter, cursor, cancellation);

    // Нельзя незаметно сдвинуть границу при записи timestamptz или передать MinValue как -infinity.
    internal static bool ValidWindow(ScheduleWindow window) =>
        window.Valid && window.End - window.Start <= ScheduleReadLimits.WindowSpan &&
        window.Start > DateTimeOffset.MinValue && window.Start.UtcTicks % TimeSpan.TicksPerMicrosecond == 0 &&
        window.End.UtcTicks % TimeSpan.TicksPerMicrosecond == 0;

    private async ValueTask<BookingListRead> ReadPageAsync(BookingSelection? selection, BookingReadView view,
        ScheduleWindow? window, int pageSize, ReadBookingState? filter, BookingCursor? cursor, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (pageSize is < 1 or > MaxPage || filter is { } state && !ValidState(state) ||
            window is { } range && !ValidWindow(range))
            return new(ScopedReadStatus.Unavailable);

        var result = await FetchAsync(selection, view, null, window, filter, cursor, cancellation);
        if (result is null || selection is not { } selected)
            return new(ScopedReadStatus.Unavailable);

        // На этой стадии уже нет ни одной строки без объектного allow. Пользовательские фильтр и страница позже.
        var ordered = result.Rows.Where(row => filter is null || row.State == filter)
            .OrderBy(row => row.Window.Start).ThenBy(row => row.Id).ToArray();

        var from = 0;
        if (cursor is { } position)
        {
            var index = Array.FindIndex(ordered, row => row.Id == position.AfterId && row.Window.Start == position.AfterStart);
            if (index < 0)
                return new(ScopedReadStatus.Unavailable);
            from = index + 1;
        }

        var page = ordered.Skip(from).Take(pageSize).ToArray();
        BookingCursor? next = from + page.Length < ordered.Length
            ? new(selected, view, result.Authority.AccessRevision, result.Authority.DataRevision, filter,
                page[^1].Window.Start, page[^1].Id, window)
            : null;
        return new(ScopedReadStatus.Found, new(Array.AsReadOnly(page), next));
    }

    private async ValueTask<AuthorizedBatch?> FetchAsync(BookingSelection? selection, BookingReadView view, Guid? id,
        ScheduleWindow? window, ReadBookingState? filter, BookingCursor? cursor, CancellationToken cancellation)
    {
        if (selection is not { Valid: true } selected || ActionFor(view) is not { } action)
            return null;

        try
        {
            var authority = await facts.ReadAuthorityAsync(selected, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!IsCoarseAllow(authority, selected, view, action) || authority is null ||
                cursor is { } token && (token.Selection != selected || token.View != view || token.Filter != filter ||
                    token.AccessRevision != authority.AccessRevision || token.DataRevision != authority.DataRevision ||
                    token.Window != window || token.AfterId == Guid.Empty))
            {
                return null;
            }

            // Авторизация области/субъекта до любого чтения объекта или списка, не по состоянию клиентской страницы.
            var demand = new BookingReadDemand(selected, view, authority.AccessRevision, authority.DataRevision,
                id, id is null ? ListTake : 2, window);
            var batch = await facts.ReadBookingsAsync(demand, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var maximum = id is null ? MaxCandidates : 1;
            if (batch is not { Freshness: ReadFreshness.Current, Rows: not null } || batch.Demand != demand ||
                batch.Rows.Count > maximum)
            {
                return null;
            }

            var rows = new List<BookingReadRow>(batch.Rows.Count);
            var seen = new HashSet<Guid>();
            foreach (var row in batch.Rows)
            {
                // Противоречивый ответ источника не превращается в пустую или частичную «успешную» выдачу.
                if (row is not { Freshness: ReadFreshness.Current, Deleted: false } || row.Scope != selected.Scope ||
                    row.Id == Guid.Empty || row.ClientId == Guid.Empty || row.CoachId == Guid.Empty ||
                    (view != BookingReadView.CoachOwn && row.ClientId is null) ||
                    (id is not null && row.Id != id) || !seen.Add(row.Id) || !row.Window.Valid || !ValidState(row.State) ||
                    (window is { } range && !range.Overlaps(row.Window)) ||
                    !StandRolePolicy.Allows(authority.Context, authority.Assignment, action,
                        new(row.Scope, RelatedSubject(view, row.ClientId, row.CoachId))))
                {
                    return null;
                }

                rows.Add(new(row.Id, new(row.Window.Start.ToUniversalTime(), row.Window.End.ToUniversalTime()), row.State));
            }

            // Новое чтение подтверждает обе ревизии и сами факты. Это снимок на момент проверки, не кеш полномочий.
            var current = await facts.ReadAuthorityAsync(selected, cancellation);
            cancellation.ThrowIfCancellationRequested();
            return current == authority ? new(authority, rows.ToArray()) : null;
        }
        catch (TimeoutException)
        {
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool IsCoarseAllow(
        BookingReadAuthority? authority, BookingSelection selection, BookingReadView view, StandAction action) =>
        authority is { Freshness: ReadFreshness.Current, AccessRevision: > 0, DataRevision: > 0 } &&
        authority.Context.Scope == selection.Scope && authority.Context.SubjectId == selection.SubjectId &&
        StandRolePolicy.Allows(authority.Context, authority.Assignment, action,
            new(selection.Scope, RelatedSubject(view, selection.SubjectId, selection.SubjectId)));

    private static Guid? RelatedSubject(BookingReadView view, Guid? client, Guid? coach) => view switch
    {
        BookingReadView.ClientOwn => client,
        BookingReadView.CoachOwn => coach,
        _ => null
    };

    private static StandAction? ActionFor(BookingReadView view) => view switch
    {
        BookingReadView.ClientOwn => StandAction.ReadOwnBooking,
        BookingReadView.CoachOwn => StandAction.ReadCoachSchedule,
        BookingReadView.VenueCalendar => StandAction.ReadVenueCalendar,
        _ => null
    };

    private static bool ValidState(ReadBookingState state) =>
        state is ReadBookingState.Held or ReadBookingState.Confirmed or ReadBookingState.Cancelled;

    private sealed record AuthorizedBatch(BookingReadAuthority Authority, BookingReadRow[] Rows);
}
