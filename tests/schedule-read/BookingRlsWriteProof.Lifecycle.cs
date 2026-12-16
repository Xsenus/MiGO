using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using MiGO.Api.Hosting;
using MiGO.Api.Modules.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class BookingRlsWriteProof
{
    private const string LifecycleTicketHeader = "X-MiGO-Proof";
    private const string BeforeScope = "b4_before_scope";
    private int postLeaseEntries;
    private enum Plan { Plain, GateAfterUpdate, PreCommit40001 }
    private enum Outcome { Denied, Committed, KnownRollback, FailedUnknown }

    // Проба управляет точкой отказа in-process, HTTP параметр не включает инъекцию.
    private sealed class Ticket(StandSessionSelection session, Plan plan)
    {
        internal StandSessionSelection Session { get; } = session;
        internal Plan Plan { get; } = plan;
        internal TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int? ScopedUpdates { get; set; }
        internal Outcome? Result { get; set; }
        internal bool SavepointCleared { get; set; }
    }

    private async Task RunLifecycleAsync(CancellationToken ct)
    {
        // B3 уже остановился. Python сверил полный committed снимок и запустил отдельный процесс B4.
        Booking[] initialA = [new(A1, 1, 2), new(A1, 2, 1), new(A2, 1, 3)];
        Booking[] initialB = [new(B1, 1, 4), new(B1, 2, 4)];
        await RequireStateAsync(ClubA, initialA, ct);
        await RequireStateAsync(ClubB, initialB, ct);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var tickets = new ConcurrentDictionary<string, Ticket>(StringComparer.Ordinal);
        await using var app = builder.Build();
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!StandAccess.IsDirectLoopback(context) || !HttpMethods.IsPost(context.Request.Method))
            {
                await Reply(Outcome.Denied).ExecuteAsync(context);
                return;
            }
            try
            {
                await next(context);
            }
            catch (Exception) when (!context.Response.HasStarted)
            {
                // Не выдаём SQL, исключение или признак, что можно повторить неизвестный COMMIT.
                await Reply(Outcome.FailedUnknown).ExecuteAsync(context);
            }
        });
        app.MapPost("/_proof/write/{tenant:guid}/{venue:guid}/{booking:int}/{item:int}",
            async (HttpContext context, Guid tenant, Guid venue, int booking, int item) =>
            {
                if (booking <= 0 || item <= 0 || !context.Request.Headers.TryGetValue(LifecycleTicketHeader, out var values) ||
                    values.Count != 1 || values[0] is not { } key || !tickets.TryRemove(key, out var ticket))
                    return Reply(Outcome.Denied);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(6));
                var result = await ExecutePostAsync(ticket, new(tenant, RoleScopeKind.Venue, venue), booking, item, deadline.Token);
                return Reply(result);
            });
        app.MapFallback(() => Reply(Outcome.Denied));
        await app.StartAsync(ct);
        try
        {
            var listeners = app.Urls.ToArray();
            Require(listeners.Length == 1 && Uri.TryCreate(listeners[0], UriKind.Absolute, out var actual) &&
                    actual.Scheme == Uri.UriSchemeHttp && actual.Host == IPAddress.Loopback.ToString() &&
                    actual.Port > 0 && actual.AbsolutePath == "/" && actual.Query.Length == 0,
                "Ожидался ровно один локальный listener записи.");
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(listeners[0]),
                Timeout = TimeSpan.FromSeconds(8),
            };

            string Issue(Ticket ticket)
            {
                var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                Require(tickets.TryAdd(key, ticket), "Не выдан одноразовый ticket.");
                return key;
            }

            async Task Expect(HttpMethod method, string key, RoleScope scope, int booking, int item, Outcome expected)
            {
                using var request = new HttpRequestMessage(method,
                    $"/_proof/write/{scope.TenantId:D}/{scope.VenueId:D}/{booking}/{item}");
                request.Headers.Add(LifecycleTicketHeader, key);
                using var response = await client.SendAsync(request, ct);
                var (code, json) = expected switch
                {
                    Outcome.Committed => (HttpStatusCode.OK, """{"status":"committed"}"""),
                    Outcome.Denied => (HttpStatusCode.NotFound, """{"code":"write_unavailable"}"""),
                    _ => (HttpStatusCode.ServiceUnavailable, """{"code":"write_failed"}"""),
                };
                Require(response.StatusCode == code && response.Headers.CacheControl?.NoStore is true &&
                        response.Content.Headers.ContentType?.MediaType == "application/json" &&
                        await response.Content.ReadAsStringAsync(ct) == json,
                    "Ответ POST не совпал с безопасной ожидаемой формой.");
            }

            void VerifyResult(string key, Ticket ticket, Outcome expected, int scopedUpdates, bool savepoint = false)
            {
                Require(!tickets.ContainsKey(key) && ticket.Result == expected &&
                        ticket.ScopedUpdates == scopedUpdates && ticket.SavepointCleared == savepoint,
                    "Не совпали транзакционный исход, число записей, savepoint или погашение ticket.");
            }

            var revoke = new Ticket(Revokable, Plan.GateAfterUpdate);
            var revokeKey = Issue(revoke);
            // GET не тратит действующий ticket. Вторая попытка POST во время удержания — уже replay.
            var beforeGet = Volatile.Read(ref postLeaseEntries);
            await Expect(HttpMethod.Get, revokeKey, A1, 1, 1, Outcome.Denied);
            Require(tickets.ContainsKey(revokeKey) && revoke.Result is null &&
                    Volatile.Read(ref postLeaseEntries) == beforeGet,
                "GET потратил ticket запроса записи или запросил lease PostgreSQL.");
            var inflight = Expect(HttpMethod.Post, revokeKey, A1, 1, 1, Outcome.Denied);
            try
            {
                var reached = await Task.WhenAny(revoke.Written.Task, inflight).WaitAsync(ct);
                Require(reached == revoke.Written.Task && !inflight.IsCompleted,
                    "Запрос завершился до контролируемого окна отзыва.");
                var observed = scopedAttempts;
                var activeLease = Volatile.Read(ref postLeaseEntries);
                Require(activeLease == beforeGet + 1, "Разрешённый POST не вошёл ровно в один lease.");
                await Expect(HttpMethod.Post, revokeKey, A1, 1, 1, Outcome.Denied);
                Require(observed == scopedAttempts && activeLease == Volatile.Read(ref postLeaseEntries),
                    "Replay во время первого запроса дошёл до lease или предметного UPDATE.");
                identity.RevokeSession(Revokable.SessionId);
            }
            finally
            {
                revoke.Proceed.TrySetResult();
                await inflight;
            }
            VerifyResult(revokeKey, revoke, Outcome.Denied, 1);
            await RequireStateAsync(ClubA, initialA, ct);
            await RequireStateAsync(ClubB, initialB, ct);

            var stale = new Ticket(Revokable, Plan.Plain);
            var staleKey = Issue(stale);
            await Expect(HttpMethod.Post, staleKey, A1, 1, 1, Outcome.Denied);
            VerifyResult(staleKey, stale, Outcome.Denied, 0);
            await RequireStateAsync(ClubA, initialA, ct);

            // До COMMIT сервер PostgreSQL прерывает попытку контролируемым 40001, без тайминга.
            var failed = new Ticket(AdminA, Plan.PreCommit40001);
            var failedKey = Issue(failed);
            await Expect(HttpMethod.Post, failedKey, A1, 1, 1, Outcome.KnownRollback);
            VerifyResult(failedKey, failed, Outcome.KnownRollback, 1, savepoint: true);
            await RequireStateAsync(ClubA, initialA, ct);
            await RequireStateAsync(ClubB, initialB, ct);
            var beforeReplay = scopedAttempts;
            var beforeReplayLease = Volatile.Read(ref postLeaseEntries);
            await Expect(HttpMethod.Post, failedKey, A1, 1, 1, Outcome.Denied);
            Require(scopedAttempts == beforeReplay && beforeReplayLease == Volatile.Read(ref postLeaseEntries),
                "Погашенный ticket после ошибки дошёл до lease или предметного UPDATE.");

            // Явный повтор разрешён только после подтверждённого отката. Свежая попытка сама проверяет сессию и GUC.
            var retry = new Ticket(AdminA, Plan.Plain);
            var retryKey = Issue(retry);
            await Expect(HttpMethod.Post, retryKey, A1, 1, 1, Outcome.Committed);
            VerifyResult(retryKey, retry, Outcome.Committed, 1);
            Require(Volatile.Read(ref postLeaseEntries) == beforeReplayLease + 1,
                "Явный корректный POST не использовал новый логический lease.");
            Booking[] committedA = [new(A1, 1, 1), new(A1, 2, 1), new(A2, 1, 3)];
            await RequireStateAsync(ClubA, committedA, ct);
            await RequireStateAsync(ClubB, initialB, ct);

            var independent = new Ticket(AdminB, Plan.Plain);
            var independentKey = Issue(independent);
            await Expect(HttpMethod.Post, independentKey, B1, 1, 1, Outcome.Committed);
            VerifyResult(independentKey, independent, Outcome.Committed, 1);
            await RequireStateAsync(ClubB, [new(B1, 1, 1), new(B1, 2, 4)], ct);
            await RequireStateAsync(ClubA, committedA, ct);
        }
        finally
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await app.StopAsync(close.Token);
        }
        Console.WriteLine("Booking RLS POST 105-05B4: revoked after real UPDATE before COMMIT; GET/replay before/after fault with zero lease entry; " +
            "precommit synthetic 40001, rollback-to before scope and full rollback; explicit retry on same PID/new XID.");
    }

    private async Task<Outcome> ExecutePostAsync(Ticket ticket, RoleScope requested, int booking, int item, CancellationToken ct)
    {
        // Считаем вход HTTP-пути к PostgreSQL, не фоновые проверки снимка драйвером.
        Interlocked.Increment(ref postLeaseEntries);
        await using var c = await source.OpenConnectionAsync(ct);
        await RequireCleanAsync(c, ct);
        var scopedBefore = scopedAttempts;
        Outcome outcome;
        await using (var attempt = await BeginMeasuredAsync(c, ct))
        {
            if (ticket.Plan == Plan.PreCommit40001)
                await attempt.Transaction.SaveAsync(BeforeScope, ct);

            var affected = await TryMoveAsync(c, attempt, ticket.Session, requested, booking, item, ct);
            if (affected != 1)
            {
                await attempt.Transaction.RollbackAsync(ct);
                outcome = Outcome.Denied;
            }
            else
            {
                // Этот путь достижим только после точного равенства запрошенной области доверенному назначению.
                await RequirePendingValueAsync(c, attempt, requested, booking, item, ct);
                if (ticket.Plan == Plan.GateAfterUpdate)
                {
                    // TryMove сверил количество и PID/XID реально завершённого UPDATE, а COMMIT ещё не вызван.
                    ticket.Written.TrySetResult();
                    await ticket.Proceed.Task.WaitAsync(ct);
                }

                if (ticket.Plan == Plan.PreCommit40001)
                {
                    // Перехват относится исключительно к этому запросу до COMMIT.
                    await ForcePreCommitRollbackAsync(c, attempt, ct);
                    ticket.SavepointCleared = true;
                    outcome = Outcome.KnownRollback;
                }
                else
                {
                    await RequireSameTransactionAsync(c, attempt, ct);
                    // Снова читаем полномочия после UPDATE, до COMMIT и до формирования успешного ответа.
                    if (AuthorizeMove(ticket.Session, requested) is null)
                    {
                        await attempt.Transaction.RollbackAsync(ct);
                        outcome = Outcome.Denied;
                    }
                    else
                    {
                        await attempt.Transaction.CommitAsync(ct);
                        outcome = Outcome.Committed;
                    }
                }
            }
        }
        // Даже до сброса lease RLS не даёт строк без области. Ошибочный/неизвестный COMMIT не обрабатываем как повторяемый.
        await RequireCleanAsync(c, ct);
        ticket.ScopedUpdates = scopedAttempts - scopedBefore;
        ticket.Result = outcome;
        return outcome;
    }

    private static async Task RequirePendingValueAsync(NpgsqlConnection c, MeasuredAttempt attempt,
        RoleScope scope, int booking, int item, CancellationToken ct)
    {
        // Значение изменилось внутри транзакции, результат ещё не доступен внешнему вызову через COMMIT.
        await using var sql = new NpgsqlCommand("""
            SELECT item_id, pg_backend_pid(), pg_current_xact_id()::text FROM booking_write_probe.booking
            WHERE tenant_id = @tenant AND venue_id = @venue AND id = @booking
            """, c, attempt.Transaction);
        sql.Parameters.AddWithValue("tenant", scope.TenantId);
        sql.Parameters.AddWithValue("venue", scope.VenueId ?? throw new ProofFailure("Нет назначенной площадки."));
        sql.Parameters.AddWithValue("booking", booking);
        await using var row = await sql.ExecuteReaderAsync(ct);
        Require(await row.ReadAsync(ct) && row.GetInt32(0) == item && row.GetInt32(1) == attempt.Pid &&
                row.GetString(2) == attempt.Xid && !await row.ReadAsync(ct),
            "До COMMIT новое значение не подтверждено в своей транзакции.");
    }

    private static async Task ForcePreCommitRollbackAsync(NpgsqlConnection c, MeasuredAttempt attempt, CancellationToken ct)
    {
        try
        {
            await using var fault = new NpgsqlCommand("""
                DO $$ BEGIN RAISE EXCEPTION 'synthetic pre-commit rollback' USING ERRCODE = '40001'; END $$;
                """, c, attempt.Transaction);
            await fault.ExecuteNonQueryAsync(ct);
            throw new ProofFailure("Нет ожидаемого контролируемого отказа PostgreSQL.");
        }
        catch (PostgresException error) when (error.SqlState == "40001")
        {
            await attempt.Transaction.RollbackAsync(BeforeScope, ct);
            await RequireSameTransactionAsync(c, attempt, ct);
            await using var clean = new NpgsqlCommand("""
                SELECT NULLIF(current_setting('migo.b3_tenant_id', true), '') IS NULL
                    AND booking_write_probe.tenant_scope() IS NULL
                    AND NOT EXISTS (SELECT FROM booking_write_probe.booking)
                """, c, attempt.Transaction);
            Require(await clean.ExecuteScalarAsync(ct) is true, "ROLLBACK TO не снял исходный tenant GUC и видимость RLS.");
            // Продолжения бизнес-команды в восстановленном savepoint нет. Завершаем неудачную попытку целиком.
            await attempt.Transaction.RollbackAsync(ct);
        }
    }

    private static IResult Reply(Outcome status) => status switch
    {
        Outcome.Committed => Results.Json(new { status = "committed" }),
        Outcome.Denied => Results.Json(new { code = "write_unavailable" }, statusCode: 404),
        _ => Results.Json(new { code = "write_failed" }, statusCode: 503),
    };
}
