using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MiGO.Api.Hosting;
using MiGO.Api.Modules.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class MoveReceiptProof
{
    private const string AbortPath = "/_proof/move";
    private const string ProofHeader = "X-MiGO-Proof";
    private const string AbortCommandKey = "fixture-request-abort";

    private sealed record RequestFinish(bool RequestCanceled, ObservedVenueBookingMove? Move = null);

    private sealed class RequestTicket(VerifiedVenueCalendarContext context, VenueBookingMoveCommand command, bool pause)
    {
        internal VerifiedVenueCalendarContext Context { get; } = context;
        internal VenueBookingMoveCommand Command { get; } = command;
        internal bool Pause { get; } = pause;
        internal TaskCompletionSource<VenueBookingPendingAttempt> Pending { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RequestAborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<RequestFinish?> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task RunRequestAbortAsync(PostgresVenueBookingMove api, NpgsqlDataSource writer,
        NpgsqlConnection observe, string run, int writerPid, Snapshot a1, Snapshot a2, Snapshot b1, CancellationToken ct)
    {
        Require(a1.Item == A1New && a2.Item == A2Item && b1.Item == B1New && b1.BookingRevision == 2 && b1.Receipts == 1,
            "C4 нужен завершённый снимок C3 с отдельным A и сохранённой квитанцией B.");
        var b = Context("fixture-b", B, Account, 7);
        var fresh = Context("fixture-b", B, Account, 9);
        var prior = new VenueBookingMoveCommand(V1, Booking, B1New, 1, Key);
        var priorReceipt = new VenueBookingMoveReceipt(Booking, B1New, 2);
        var intent = new VenueBookingMoveCommand(V1, Booking, B1Old, 2, AbortCommandKey);
        var receipt = new VenueBookingMoveReceipt(Booking, B1Old, 3);
        var accepted = 0;
        var tickets = new ConcurrentDictionary<string, RequestTicket>(StringComparer.Ordinal);
        await using var app = CreateReceiptProofHost();
        app.MapPost(AbortPath, async (HttpContext http) =>
        {
            if (!http.Request.Headers.TryGetValue(ProofHeader, out var values) || values.Count != 1 ||
                values[0] is not { } key || !tickets.TryRemove(key, out var ticket))
                return Reject();

            Interlocked.Increment(ref accepted);
            using var nativeAbort = http.RequestAborted.Register(() => ticket.RequestAborted.TrySetResult());
            RequestFinish? finished = null;
            try
            {
                var result = await api.MoveObservedAsync(ticket.Context, ticket.Command, http.RequestAborted,
                    async (pending, moveCt) =>
                    {
                        Require(ticket.Pending.TrySetResult(pending), "Команда повторно вошла в предкоммитный барьер.");
                        if (ticket.Pause)
                        {
                            // Никто не даёт разрешения на COMMIT. Только отмена завершает ожидание.
                            var unreleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            await unreleased.Task.WaitAsync(moveCt);
                        }
                    });
                finished = new(false, result);
                return result.Result.Status == VenueBookingMoveStatus.Committed
                    ? Results.Json(new { status = "committed" })
                    : Results.Json(new { code = "write_unknown" }, statusCode: 503);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                // Move уже покинул транзакционную область; ответа по оборванному сокету не требуется.
                finished = new(true);
                return Results.Empty;
            }
            finally
            {
                ticket.Finished.TrySetResult(finished);
            }
        });
        app.MapFallback(() => Reject());
        await app.StartAsync(ct);
        try
        {
            var address = ReceiptProofAddress(app);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = address, Timeout = TimeSpan.FromSeconds(8),
            };

            string Issue(RequestTicket ticket)
            {
                var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                Require(tickets.TryAdd(token, ticket), "Не выдан одноразовый ticket.");
                return token;
            }

            async Task ExpectPostAsync(string token, HttpStatusCode status, string body)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, AbortPath);
                request.Headers.Add(ProofHeader, token);
                using var response = await client.SendAsync(request, ct);
                Require(response.StatusCode == status && response.Headers.CacheControl?.NoStore is true &&
                        response.Content.Headers.ContentType?.MediaType == "application/json" &&
                        await response.Content.ReadAsStringAsync(ct) == body,
                    "POST вернул неожиданную форму ответа.");
            }

            async Task RequireSnapshotsAsync(Snapshot expectedB)
            {
                Require(await StateAsync(observe, A, V1, ct) == a1 && await StateAsync(observe, A, V2, ct) == a2 &&
                        await StateAsync(observe, B, V1, ct) == expectedB,
                    "Независимый снимок связей, ревизий или квитанций не совпал.");
            }

            var interrupted = new RequestTicket(b, intent, pause: true);
            var initialToken = Issue(interrupted);
            VenueBookingPendingAttempt aborted;
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, address.Port, ct);
                using var stream = new NetworkStream(socket, ownsSocket: false);
                var request = Encoding.ASCII.GetBytes($"POST {AbortPath} HTTP/1.1\r\nHost: 127.0.0.1:{address.Port}\r\n" +
                    $"{ProofHeader}: {initialToken}\r\nContent-Length: 0\r\n\r\n");
                await stream.WriteAsync(request, ct);
                var firstSignal = await Task.WhenAny(interrupted.Pending.Task, interrupted.Finished.Task).WaitAsync(ct);
                Require(ReferenceEquals(firstSignal, interrupted.Pending.Task), "Move завершился, не дойдя до барьера C4.");
                aborted = await interrupted.Pending.Task;
                Require(aborted.BackendPid == writerPid && aborted.BackendPid != observe.ProcessID &&
                        !interrupted.Finished.Task.IsCompleted && !interrupted.RequestAborted.Task.IsCompleted,
                    "Не наблюдалась активная транзакция после CAS/claim, но до обрыва.");
                await RequireSnapshotsAsync(b1);
                Require(!interrupted.Finished.Task.IsCompleted && !interrupted.RequestAborted.Task.IsCompleted,
                    "Запрос завершился до закрытия клиентского сокета.");
                // Живой IPv4 loopback TCP: клиент закрывает именно этот сокет с RST. Не HttpContext.Abort и не Cancel().
                socket.LingerState = new(true, 0);
                socket.Dispose();
            }
            Require(await interrupted.Finished.Task.WaitAsync(ct) is { RequestCanceled: true, Move: null },
                "Нативная отмена запроса не завершила Move до COMMIT.");
            await interrupted.RequestAborted.Task.WaitAsync(ct);
            await RequireSnapshotsAsync(b1);
            Require(await PersistentBookingMoveProof.CleanWriterAsync(writer, run, ct) == writerPid,
                "После RequestAborted ожидался тот же backend, без reset, tenant/principal/venue и видимых строк.");
            await using (var free = new NpgsqlCommand("""
                SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid=@pid AND state='idle' AND backend_xid IS NULL)
                    AND NOT EXISTS (SELECT FROM pg_locks WHERE pid=@pid AND locktype='advisory')
                """, observe))
            {
                free.Parameters.AddWithValue("pid", writerPid);
                Require(await free.ExecuteScalarAsync(ct) is true, "У writer осталась транзакция или advisory lock.");
            }

            await ExpectPostAsync(initialToken, HttpStatusCode.NotFound, """{"code":"write_unavailable"}""");
            Require(Volatile.Read(ref accepted) == 1, "Погашенный ticket запустил ещё одну попытку Move.");
            await UnknownAsync(api, fresh, intent, ct);
            Expect(await api.ReconcileObservedAsync(fresh, prior, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, priorReceipt);
            await RequireSnapshotsAsync(b1);

            // Это решение тест-драйвера после точного независимого снимка, не retry HTTP и не вывод из NoReceipt.
            var explicitRetry = new RequestTicket(fresh, intent, pause: false);
            await ExpectPostAsync(Issue(explicitRetry), HttpStatusCode.OK, """{"status":"committed"}""");
            var subsequent = await explicitRetry.Pending.Task.WaitAsync(ct);
            Require(subsequent.BackendPid == writerPid && subsequent.Xid != aborted.Xid &&
                    Volatile.Read(ref accepted) == 2, "Явный POST не показал один новый XID на том же физическом backend.");
            var confirmed = await explicitRetry.Finished.Task.WaitAsync(ct);
            Require(confirmed is { RequestCanceled: false, Move: not null }, "Нет результата явной новой команды.");
            Expect(confirmed!.Move!.Value, VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, receipt);
            Expect(await api.ReconcileObservedAsync(fresh, prior, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, priorReceipt);
            Expect(await api.ReconcileObservedAsync(fresh, intent, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, receipt);
            await RequireSnapshotsAsync(Applied(b1, B1Old));
            Require(await PersistentBookingMoveProof.CleanWriterAsync(writer, run, ct) == writerPid,
                "После явного COMMIT не вернулся тот же чистый backend.");
        }
        finally
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await app.StopAsync(close.Token);
        }

        Console.WriteLine("Persistent receipt 105-05C4: loopback TCP RST after verified CAS and pending receipt; " +
            "native RequestAborted, exact rollback, same clean PID; explicit fresh POST on a new XID, prior receipt preserved.");
    }

    private static WebApplication CreateReceiptProofHost()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1));
        var app = builder.Build();
        app.Use(async (HttpContext http, RequestDelegate next) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!StandAccess.IsDirectLoopback(http) || !HttpMethods.IsPost(http.Request.Method))
            {
                await Reject().ExecuteAsync(http);
                return;
            }

            try
            {
                await next(http);
            }
            catch (Exception) when (!http.Response.HasStarted)
            {
                if (!http.RequestAborted.IsCancellationRequested)
                    await Results.Json(new { code = "write_unknown" }, statusCode: 503).ExecuteAsync(http);
            }
        });
        return app;
    }

    private static Uri ReceiptProofAddress(WebApplication app)
    {
        var listeners = app.Urls.ToArray();
        Require(listeners.Length == 1 && Uri.TryCreate(listeners[0], UriKind.Absolute, out var bound) &&
                bound.Scheme == Uri.UriSchemeHttp && bound.Host == IPAddress.Loopback.ToString() &&
                bound.Port > 0 && bound.AbsolutePath == "/" && bound.Query.Length == 0 &&
                bound.UserInfo.Length == 0 && bound.Fragment.Length == 0,
            "Ожидался один listener HTTP на 127.0.0.1.");
        return new Uri(listeners[0]);
    }

    private static IResult Reject() => Results.Json(new { code = "write_unavailable" }, statusCode: 404);
}
