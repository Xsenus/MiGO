using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Hosting;
using MiGO.Api.Modules.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class BookingRlsReadProof
{
    private const string TicketHeader = "X-MiGO-Proof";
    private const string DeniedCode = "booking_unavailable";
    private static readonly Guid NotFound = Guid.Parse("4f000000-0000-0000-0000-000000000001");
    private const string FailureCode = "booking_temporarily_unavailable";

    private sealed class TransportCase(StandSessionSelection session, End outcome, Action? afterRows)
    {
        internal StandSessionSelection Session { get; } = session;
        internal End Outcome { get; } = outcome;
        internal Action? AfterRows { get; } = afterRows;
        internal FixtureFacts? Facts { get; set; }
        internal bool VerifiedSqlFault { get; set; }
    }

    private async Task RunTransportAsync(CancellationToken ct)
    {
        // Хост создаётся внутри процесса пробы. Внешние параметры bind, URL, прокси и токены не принимаются.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));

        var fixedClock = new FixedClock(Start.AddHours(7));
        var identity = new StandIdentityBoundary(fixedClock,
            new[] { SessionA1, SessionA2, SessionB1, MemberSessionA }.Select(
                s => new StandSessionFact(s, Start.AddHours(6), Start.AddHours(8))),
            [new(A, Subject), new(B, Subject), new(A, Member)], []);
        var assignments = new Dictionary<Guid, RoleAssignment>
        {
            [SessionA1.SessionId] = Grant(A1),
            [SessionA2.SessionId] = Grant(A2),
            [SessionB1.SessionId] = Grant(B1),
            [MemberSessionA.SessionId] = Grant(A2, Member),
        };
        // Одноразовый ticket создаётся только тестом in-process; не реальный токен и не серверная аутентификация.
        var tickets = new ConcurrentDictionary<string, TransportCase>(StringComparer.Ordinal);
        await using var app = builder.Build();
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!StandAccess.IsDirectLoopback(context) || !HttpMethods.IsGet(context.Request.Method))
            {
                await Unavailable().ExecuteAsync(context);
                return;
            }
            try
            {
                await next(context);
            }
            catch (Exception) when (!context.Response.HasStarted)
            {
                // Никакого debug body. Незапланированный сбой не засчитывается как успешный сценарий.
                await Faulted().ExecuteAsync(context);
            }
        });
        app.MapGet("/_proof/booking/{tenant:guid}/{venue:guid}/{id:guid}",
            async (HttpContext context, Guid tenant, Guid venue, Guid id) =>
            {
                if (!context.Request.Headers.TryGetValue(TicketHeader, out var values) || values.Count != 1 ||
                    values[0] is not { } ticket || !tickets.TryRemove(ticket, out var request))
                    return Unavailable();

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    return await ReadOnTransportAsync(identity, assignments, request, tenant, venue, id, deadline.Token);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    return Faulted();
                }
            });
        // Неизвестный путь (включая отсутствующие продуктовые endpoints) ничего не делает с ticket.
        app.MapFallback(() => Unavailable());
        await app.StartAsync(ct);
        try
        {
            var listeners = app.Urls.ToArray();
            Require(listeners.Length == 1 && Uri.TryCreate(listeners[0], UriKind.Absolute, out var actual) &&
                    actual.Scheme == Uri.UriSchemeHttp && actual.Host == IPAddress.Loopback.ToString() &&
                    actual.Port > 0 && actual.AbsolutePath == "/" && actual.Query.Length == 0,
                "Проба HTTP ожидает ровно один listener 127.0.0.1, без дополнительных адресов.");
            var url = new Uri(listeners[0]);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = url,
                Timeout = TimeSpan.FromSeconds(5),
            };

            async Task Check(string label, RoleScope scope, Guid id, StandSessionSelection? session = null,
                BookingReadRow? expected = null, int? sqlRows = null, End end = End.Commit,
                Action? afterRows = null, (string Ticket, TransportCase Case)? prepared = null)
            {
                using var query = new HttpRequestMessage(HttpMethod.Get, PathFor(scope, id));
                var scenario = prepared?.Case ?? (session is { } current ? new TransportCase(current, end, afterRows) : null);
                if (prepared is { } ready)
                    Require(tickets.TryGetValue(ready.Ticket, out var pending) && ReferenceEquals(pending, scenario),
                        "Заранее выданный ticket был использован вне разрешённого запроса.");
                var ticket = prepared?.Ticket ?? (scenario is not null ? IssueTicket(scenario) : null);
                if (ticket is not null)
                    query.Headers.Add(TicketHeader, ticket);

                try
                {
                    using var response = await client.SendAsync(query, ct);
                    Require(response.Headers.CacheControl?.NoStore is true &&
                            response.Content.Headers.ContentType?.MediaType == "application/json",
                        $"HTTP не вернул ожидаемые безопасные заголовки ({label}).");
                    var body = await response.Content.ReadAsStringAsync(ct);
                    if (expected is { } booking)
                    {
                        Require(response.StatusCode == HttpStatusCode.OK, $"Неверный статус видимой записи ({label}).");
                        using var json = JsonDocument.Parse(body);
                        var root = json.RootElement;
                        Require(root.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(
                                    new[] { "endsAt", "id", "startsAt", "state" }) &&
                                root.GetProperty("id").GetGuid() == booking.Id &&
                                root.GetProperty("startsAt").GetDateTimeOffset() == booking.Window.Start &&
                                root.GetProperty("endsAt").GetDateTimeOffset() == booking.Window.End &&
                                root.GetProperty("state").GetString() == "confirmed",
                            $"JSON вышел за схему или вернул неверную проекцию ({label}).");
                    }
                    else
                    {
                        // Отсутствие записи, чужой объект и устаревшая сессия не раскрывают существование.
                        var fault = end == End.SqlFault;
                        Require(response.StatusCode == (fault ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NotFound) &&
                                body == (fault ? """{"code":"booking_temporarily_unavailable"}""" : """{"code":"booking_unavailable"}"""),
                            $"HTTP раскрыл различимую причину отказа или внутреннюю ошибку ({label}).");
                    }

                    var facts = scenario?.Facts;
                    if (scenario is null)
                    {
                        Require(facts is null, $"Запрос без надежного транспорта/ticket дошёл до хранилища ({label}).");
                    }
                    else
                    {
                        Require(facts is not null && facts.BookingReads == (sqlRows.HasValue ? 1 : 0) &&
                                facts.LastRows == sqlRows && facts.MatchedEfAndRaw == sqlRows.HasValue &&
                                facts.AuthorityReads == (sqlRows.HasValue && end != End.SqlFault ? 2 : 1) &&
                                scenario.VerifiedSqlFault == (end == End.SqlFault),
                            $"Неверное число запросов или не сверены EF/raw ({label}).");
                    }
                    // До локальной уборки: повторная попытка не должна пройти именно из-за погашения на сервере.
                    Require(ticket is null || !tickets.ContainsKey(ticket),
                        $"Сервер не погасил использованный ticket ({label}).");
                }
                finally
                {
                    if (ticket is not null)
                        tickets.TryRemove(ticket, out _);
                }
            }

            string IssueTicket(TransportCase scenario)
            {
                var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                Require(tickets.TryAdd(ticket, scenario), "Не зарегистрирован одноразовый ticket.");
                return ticket;
            }

            async Task RejectWithoutScopedAccess(HttpMethod method, string path, string ticket, bool stillPending,
                string? host = null, string? proxyHeader = null)
            {
                TransportCase? pending = null;
                if (stillPending)
                    Require(tickets.TryGetValue(ticket, out pending) && pending.Facts is null,
                        "Подготовленный ticket уже обращался к fixture.");
                using var query = new HttpRequestMessage(method, path);
                query.Headers.Add(TicketHeader, ticket);
                // Host подменяется только в заголовке, адрес соединения остаётся 127.0.0.1.
                if (host is not null)
                    query.Headers.Host = host;
                if (proxyHeader is not null)
                    query.Headers.Add(proxyHeader, proxyHeader == "Forwarded" ? "for=127.0.0.1" : "127.0.0.1");
                using var denied = await client.SendAsync(query, ct);
                Require(denied.StatusCode == HttpStatusCode.NotFound && denied.Headers.CacheControl?.NoStore is true &&
                        await denied.Content.ReadAsStringAsync(ct) ==
                            (method == HttpMethod.Head ? "" : """{"code":"booking_unavailable"}"""),
                    "Неподдерживаемый метод, маршрут, заголовок или повтор ticket не отклонён безопасно.");
                if (stillPending)
                    Require(tickets.TryGetValue(ticket, out var untouched) && ReferenceEquals(untouched, pending) &&
                            untouched.Facts is null,
                        "Неподдерживаемый метод, маршрут или заголовок потратил ticket или дошёл до fixture.");
                else
                    Require(!tickets.ContainsKey(ticket), "Погашенный ticket неожиданно стал действительным.");
            }

            var untouchedCase = new TransportCase(SessionA1, End.Commit, afterRows: null);
            var transportTicket = IssueTicket(untouchedCase);
            var objectPath = PathFor(A1, Common);
            foreach (var method in new[] { HttpMethod.Head, HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch,
                                          HttpMethod.Delete, HttpMethod.Options })
                await RejectWithoutScopedAccess(method, objectPath, transportTicket, stillPending: true);

            await RejectWithoutScopedAccess(HttpMethod.Get, "/_proof/unknown", transportTicket, stillPending: true);
            await RejectWithoutScopedAccess(HttpMethod.Get, "/health/ready", transportTicket, stillPending: true);
            await RejectWithoutScopedAccess(HttpMethod.Get, "/api/v1/stand", transportTicket, stillPending: true);
            await RejectWithoutScopedAccess(HttpMethod.Get, objectPath, transportTicket, stillPending: true,
                host: "migo-proof.invalid");
            await RejectWithoutScopedAccess(HttpMethod.Get, objectPath, transportTicket, stillPending: true,
                proxyHeader: "Forwarded");
            await RejectWithoutScopedAccess(HttpMethod.Get, objectPath, transportTicket, stillPending: true,
                proxyHeader: "X-Forwarded-For");
            await Check("GET после неверных методов, маршрутов и заголовков", A1, Common, expected: Row(Common, 10), sqlRows: 1,
                prepared: (transportTicket, untouchedCase));
            await RejectWithoutScopedAccess(HttpMethod.Get, objectPath, transportTicket, stillPending: false);

            await Check("A1", A1, Common, SessionA1, Row(Common, 10), 1);
            await Check("B1/rollback", B1, Common, SessionB1, Row(Common, 14), 1, End.Rollback);
            await Check("A2", A2, A2Only, SessionA2, Row(A2Only, 8), 1);
            await Check("без ticket", A1, Common);
            await Check("чужой клуб", B1, Common, SessionA1);
            await Check("чужая площадка", A2, A2Only, SessionA1);
            await Check("чужой объект", A1, A2Only, SessionA1, sqlRows: 0);
            await Check("известный ID B", A1, BOnly, SessionA1, sqlRows: 0);
            await Check("несуществующий объект", A1, NotFound, SessionA1, sqlRows: 0);
            await Check("ошибка PG18 после EF/raw", A1, Common, SessionA1, sqlRows: 1, end: End.SqlFault);
            await Check("B1 после ошибки на том же backend", B1, Common, SessionB1, Row(Common, 14), 1);
            await Check("действующий участник A2", A2, A2Only, MemberSessionA, Row(A2Only, 8), 1);
            await Check("отзыв между EF/raw и выдачей", A2, A2Only, MemberSessionA, sqlRows: 1,
                afterRows: () => identity.RevokeMembership(MemberSessionA.Scope));
            await Check("повтор после отзыва", A2, A2Only, MemberSessionA);
            fixedClock.Now = Start.AddHours(8);
            await Check("истёкшая сессия", B1, Common, SessionB1);
        }
        finally
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await app.StopAsync(close.Token);
        }

        Console.WriteLine("Booking RLS HTTP 105-05B2: loopback only, opaque 404/503, method/path/Host/forwarding checks, no-store; " +
            "app LOGIN, one Npgsql backend and transaction for no-tracking EF/raw; revoked/expired context denied.");
    }

    private async Task<IResult> ReadOnTransportAsync(StandIdentityBoundary identity,
        IReadOnlyDictionary<Guid, RoleAssignment> assignments, TransportCase request,
        Guid tenant, Guid venue, Guid id, CancellationToken ct)
    {
        // Не присваиваем scope из самого запроса: FixtureFacts сопоставляет его с проверенным назначением.
        await using var connection = await source.OpenConnectionAsync(ct);
        await RequireCleanAsync(connection, ct);
        BookingObjectRead response = new(ScopedReadStatus.Unavailable);
        var fault = false;
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            await using var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx);
            await mode.ExecuteNonQueryAsync(ct);
            var facts = new FixtureFacts(connection, tx, identity, assignments, request.Session,
                physicalBackend ?? throw new ProofFailure("Нет ожидаемого PID."), transactionIds,
                request.AfterRows, request.Outcome == End.SqlFault, verifyEf: true);
            request.Facts = facts;
            try
            {
                response = await new ScopedBookingReader(facts).ReadObjectAsync(
                    new(new(tenant, RoleScopeKind.Venue, venue), request.Session.Scope.AccountId),
                    BookingReadView.VenueCalendar, id, ct);
                if (request.Outcome == End.Rollback)
                    await tx.RollbackAsync(ct);
                else
                    await tx.CommitAsync(ct);
            }
            catch (PostgresException error) when (request.Outcome == End.SqlFault && error.SqlState == "22012")
            {
                fault = true; // Успешная очистка после Dispose проверяется на том же backend до отдачи ответа.
            }
        }
        await RequireCleanAsync(connection, ct);

        if (fault)
        {
            request.VerifiedSqlFault = true;
            return Faulted();
        }
        return response is { Status: ScopedReadStatus.Found, Row: { } row }
            ? Results.Json(new { id = row.Id, startsAt = row.Window.Start, endsAt = row.Window.End, state = row.State.ToString().ToLowerInvariant() })
            : Unavailable();
    }

    private static string PathFor(RoleScope scope, Guid id) =>
        $"/_proof/booking/{scope.TenantId:D}/{scope.VenueId:D}/{id:D}";

    private static IResult Unavailable() => Results.Json(new { code = DeniedCode }, statusCode: 404);
    private static IResult Faulted() => Results.Json(new { code = FailureCode }, statusCode: 503);
}
