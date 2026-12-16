using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class MoveReceiptProof
{
    private const string LostAckKey = "fixture-http-ack";
    private const string AckPidFile = "c8-writer-pid";
    private enum AckOperation { DropAfterCommit, Reconcile, Move }
    private sealed record AckOutcome(ObservedVenueBookingMove Move, bool Aborted, bool ResponseStarted);

    private sealed class AckTicket(VerifiedVenueCalendarContext context, VenueBookingMoveCommand command, AckOperation operation)
    {
        internal VerifiedVenueCalendarContext Context { get; } = context;
        internal VenueBookingMoveCommand Command { get; } = command;
        internal AckOperation Operation { get; } = operation;
        internal TaskCompletionSource PostCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RequestAborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<AckOutcome?> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static async Task<int> RunHttpAckAsync(string path, bool reopened)
    {
        if (!OperatingSystem.IsLinux())
            return 2;
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var credentials = new string?[reopened ? 4 : 3];
        for (var i = 0; i < credentials.Length; i++)
        {
            credentials[i] = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(credentials[i]))
                return 2;
        }

        var stage = "open-fresh-backends";
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var ct = deadline.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", credentials[0]!);
            await using var writer = PersistentBookingMoveProof.Source(socket, "migo_c2_writer", credentials[1]!, proveNoReset: true);
            await using var observer = PersistentBookingMoveProof.Source(socket, "migo_bootstrap", credentials[2]!);
            await using var observe = await observer.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observe, socket.Run, "migo_bootstrap", ct);
            var pid = await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct);
            Require(pid != observe.ProcessID, "C8 нужен отдельный backend независимого снимка.");
            var pidPath = Path.Combine(socket.Path, AckPidFile);
            if (reopened)
                await RequireNewAckBackendAsync(observe, pidPath, pid, ct);

            var a1 = await StateAsync(observe, A, V1, ct);
            var a2 = await StateAsync(observe, A, V2, ct);
            var b1 = await StateAsync(observe, B, V1, ct);
            Require(a1.BookingRevision == 3 && a2.BookingRevision == 1 &&
                    b1.BookingRevision == (reopened ? 6 : 5) && b1.Receipts == (reopened ? 5 : 4) &&
                    b1.Item == (reopened ? B1New : B1Old),
                "C8 получил неожиданные версии исходного или durable снимка.");
            var context = Context("fixture-b", B, Account, reopened ? 7 : 9);
            var command = new VenueBookingMoveCommand(V1, Booking, B1New, 5, LostAckKey);
            var receipt = new VenueBookingMoveReceipt(Booking, B1New, 6);
            var effects = new StandEfBookingCas(collectEvidence: true);
            var api = new PostgresVenueBookingMove(resolver, writer, effects);
            var tickets = new ConcurrentDictionary<string, AckTicket>(StringComparer.Ordinal);
            await using var app = CreateReceiptProofHost();
            app.MapPost(AbortPath, async (HttpContext http) =>
            {
                if (!http.Request.Headers.TryGetValue(ProofHeader, out var values) || values.Count != 1 ||
                    values[0] is not { } token || !tickets.TryRemove(token, out var ticket) ||
                    http.Request.ContentLength != 2 || http.Request.Headers.ContainsKey("Transfer-Encoding"))
                    return Reject();

                var body = new byte[2];
                await http.Request.Body.ReadExactlyAsync(body, http.RequestAborted);
                if (!body.AsSpan().SequenceEqual("{}"u8))
                    return Reject();

                using var native = http.RequestAborted.Register(() => ticket.RequestAborted.TrySetResult());
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
                ObservedVenueBookingMove? result = null;
                AckOutcome? end = null;
                var observedFour = false;
                try
                {
                    if (ticket.Operation == AckOperation.Reconcile)
                        result = await api.ReconcileObservedAsync(ticket.Context, ticket.Command, bounded.Token);
                    else
                        result = await api.MoveObservedAsync(ticket.Context, ticket.Command, bounded.Token, (raw, _) =>
                        {
                            Require(!observedFour && effects.LastEvidence is { Affected: 1 } ef &&
                                    ef.Server == raw && raw.BackendPid == pid,
                                "C8 не подтвердил общий EF/raw PID/XID для четырёх записей до COMMIT.");
                            observedFour = true;
                            return ValueTask.CompletedTask;
                        });

                    if (ticket.Operation == AckOperation.DropAfterCommit)
                    {
                        Expect(result.Value, VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, receipt);
                        Require(observedFour && !http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested,
                            "C8 потерял точный барьер сразу после настоящего COMMIT и до ответа.");
                        ticket.PostCommit.TrySetResult();
                        // Никто не выпускает ответ из этого барьера; завершает только фактический обрыв клиента
                        // или предельный timeout, который не засчитывается как native RequestAborted.
                        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        await blocked.Task.WaitAsync(bounded.Token);
                    }

                    end = new(result.Value, false, http.Response.HasStarted);
                    return result.Value.Result.Status switch
                    {
                        VenueBookingMoveStatus.Committed => Results.Json(new { status = "committed" }),
                        VenueBookingMoveStatus.Indeterminate => Results.Json(new { code = "write_unknown" }, statusCode: 503),
                        _ => Reject(),
                    };
                }
                catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
                {
                    if (result is { } completed)
                        end = new(completed, true, http.Response.HasStarted);
                    return Results.Empty;
                }
                finally
                {
                    ticket.Finished.TrySetResult(end);
                }
            });
            app.MapFallback(() => Reject());
            stage = "start-loopback";
            await app.StartAsync(ct);
            try
            {
                var address = ReceiptProofAddress(app);
                string Issue(AckTicket ticket)
                {
                    var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                    Require(tickets.TryAdd(key, ticket), "C8 не выдал одноразовый fixture ticket.");
                    return key;
                }

                if (!reopened)
                {
                    var interrupted = new AckTicket(context, command, AckOperation.DropAfterCommit);
                    var token = Issue(interrupted);
                    stage = "send-complete-post";
                    using (var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                    {
                        await clientSocket.ConnectAsync(IPAddress.Loopback, address.Port, ct);
                        using var stream = new NetworkStream(clientSocket, ownsSocket: false);
                        var payload = Encoding.ASCII.GetBytes($"POST {AbortPath} HTTP/1.1\r\nHost: 127.0.0.1:{address.Port}\r\n" +
                            $"{ProofHeader}: {token}\r\nContent-Length: 2\r\n\r\n{{}}");
                        await stream.WriteAsync(payload, ct);
                        stage = "wait-postcommit-before-response";
                        var first = await Task.WhenAny(interrupted.PostCommit.Task, interrupted.Finished.Task).WaitAsync(ct);
                        Require(ReferenceEquals(first, interrupted.PostCommit.Task), "POST не дошёл до барьера после COMMIT.");
                        stage = "independent-durable-snapshot";
                        await RequireAckSnapshotAsync(observe, a1, a2, Applied(b1, B1New), ct);
                        stage = "client-rst-before-readable-response";
                        // Никакого pending client read при закрытии: проверяем ноль байтов и отсутствие EOF неблокирующим опросом.
                        Require(clientSocket.Available == 0 && !clientSocket.Poll(0, SelectMode.SelectRead) &&
                                !interrupted.Finished.Task.IsCompleted && !interrupted.RequestAborted.Task.IsCompleted,
                            "До закрытия клиента появился читаемый ответ/EOF либо обработчик завершился.");
                        clientSocket.LingerState = new(true, 0);
                        clientSocket.Dispose();
                    }
                    stage = "wait-native-request-aborted";
                    await interrupted.RequestAborted.Task.WaitAsync(ct);
                    stage = "wait-handler-after-native-abort";
                    Require(await interrupted.Finished.Task.WaitAsync(ct) is { Aborted: true, ResponseStarted: false } completed &&
                            completed.Move == new ObservedVenueBookingMove(new(VenueBookingMoveStatus.Committed, receipt),
                                VenueBookingMovePhase.Committed),
                        "Нет нативного отменённого HTTP без начала ответа после реального COMMIT.");
                    stage = "independent-snapshot-after-rst";
                    await RequireAckSnapshotAsync(observe, a1, a2, Applied(b1, B1New), ct);
                    Require(effects.Started == 1 && await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct) == pid,
                        "Оборванный HTTP не оставил ровно одну запись и чистое соединение.");
                    await using var file = new FileStream(pidPath, new FileStreamOptions
                    {
                        Access = FileAccess.Write, Mode = FileMode.CreateNew, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    });
                    await file.WriteAsync(Encoding.ASCII.GetBytes(pid.ToString(CultureInfo.InvariantCulture)), ct);
                    Console.WriteLine("Persistent receipt 105-05C8: actual COMMIT independently visible before TCP RST; " +
                        "native RequestAborted and zero HTTP response bytes, four durable rows.");
                    return 0;
                }

                stage = "fresh-http-reconcile";
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
                {
                    BaseAddress = address, Timeout = TimeSpan.FromSeconds(6),
                };

                async Task ExpectHttpAsync(AckOperation operation, VenueBookingMoveCommand requested,
                    HttpStatusCode code, string body, VenueBookingMoveStatus moveStatus,
                    VenueBookingMovePhase phase, VenueBookingMoveReceipt? expected = null)
                {
                    var ticket = new AckTicket(context, requested, operation);
                    using var request = new HttpRequestMessage(HttpMethod.Post, AbortPath)
                    {
                        Content = new StringContent("{}", Encoding.ASCII, "application/json"),
                    };
                    request.Headers.Add(ProofHeader, Issue(ticket));
                    using var result = await client.SendAsync(request, ct);
                    Require(result.StatusCode == code && result.Headers.CacheControl?.NoStore is true &&
                            result.Content.Headers.ContentType?.MediaType == "application/json" &&
                            await result.Content.ReadAsStringAsync(ct) == body,
                        "C8 новое HTTP обращение вернуло не ожидаемую безопасную форму.");
                    var outcome = await ticket.Finished.Task.WaitAsync(ct);
                    Require(outcome is { Aborted: false }, "C8 второе HTTP обращение не завершилось штатно.");
                    Expect(outcome!.Move, moveStatus, phase, expected);
                }

                await ExpectHttpAsync(AckOperation.Reconcile, command, HttpStatusCode.OK, """{"status":"committed"}""",
                    VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, receipt);
                await RequireAckSnapshotAsync(observe, a1, a2, b1, ct);
                await ExpectHttpAsync(AckOperation.Move, command, HttpStatusCode.OK, """{"status":"committed"}""",
                    VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, receipt);
                Require(effects.Started == 0, "Read-only сверка или явный replay повторили EF запись.");
                var stale = command with { Key = "fixture-http-ack-stale" };
                await ExpectHttpAsync(AckOperation.Move, stale, HttpStatusCode.NotFound, """{"code":"write_unavailable"}""",
                    VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.ExpectedVersionRejected);
                Require(effects.Started == 1 && effects.LastEvidence is { Affected: 0 },
                    "Новый ключ с прежней версией не показал именно ноль затронутых строк.");
                await ExpectHttpAsync(AckOperation.Reconcile, stale, HttpStatusCode.ServiceUnavailable, """{"code":"write_unknown"}""",
                    VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.NoReceipt);
                await RequireAckSnapshotAsync(observe, a1, a2, b1, ct);

                stage = "durable-revoke-and-http-denial";
                await using var revoker = PersistentBookingMoveProof.Source(socket, "migo_c2_revoker_b", credentials[3]!);
                await using (var revoke = await revoker.OpenConnectionAsync(ct))
                {
                    Require(revoke.ProcessID != pid && revoke.ProcessID != observe.ProcessID, "Для отзыва C8 нужен раздельный backend.");
                    await PersistentBookingMoveProof.IdentityAsync(revoke, socket.Run, "migo_c2_revoker_b", ct);
                    await using var tx = await revoke.BeginTransactionAsync(ct);
                    Require(await PersistentBookingMoveProof.RevokeAsync(revoke, tx, B, ct, account: Account),
                        "Реальный отзыв C8 не изменил действующее членство.");
                    await tx.CommitAsync(ct);
                }
                foreach (var operation in new[] { AckOperation.Reconcile, AckOperation.Move })
                    await ExpectHttpAsync(operation, command, HttpStatusCode.NotFound, """{"code":"write_unavailable"}""",
                        VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.FirstAccessDenied);
                Require(effects.Started == 1 && await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct) == pid,
                    "После отзыва выяснение/повтор запустили UPDATE или оставили scope.");
                await RequireAckSnapshotAsync(observe, a1, a2, b1, ct);
                Console.WriteLine("Persistent receipt 105-05C8: second process and distinct clean writer PID; " +
                    "fresh HTTP read-only reconciliation and explicit replay without DML, stale new key no effect, committed revocation denies result.");
                return 0;
            }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await app.StopAsync(shutdown.Token);
            }
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Persistent receipt: C8 {stage}: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      TimeoutException or OperationCanceledException or IOException or SocketException or HttpRequestException)
        {
            Console.Error.WriteLine($"Persistent receipt: C8 {stage}: {(error is ProofFailure failure ? failure.Message : error.GetType().Name)}.");
            return 1;
        }
    }

    private static async Task RequireNewAckBackendAsync(NpgsqlConnection observe, string pidPath, int pid, CancellationToken ct)
    {
        var priorFile = new FileInfo(pidPath);
        Require(OperatingSystem.IsLinux() && priorFile.Exists && priorFile.LinkTarget is null && priorFile.Length is > 0 and <= 10 &&
                File.GetUnixFileMode(pidPath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
            "C8 нужен закрытый короткий идентификатор предыдущего backend.");
        var previous = await File.ReadAllTextAsync(pidPath, ct);
        Require(int.TryParse(previous, NumberStyles.None, CultureInfo.InvariantCulture, out var old) && old > 0 && old != pid,
            "Не доказан новый физический writer PID.");
        await using var gone = new NpgsqlCommand("SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE pid=@prior)", observe);
        gone.Parameters.AddWithValue("prior", old);
        Require(await gone.ExecuteScalarAsync(ct) is true, "Предыдущий writer backend ещё существует.");
    }

    private static async Task RequireAckSnapshotAsync(NpgsqlConnection observe, Snapshot a1, Snapshot a2,
        Snapshot expectedB, CancellationToken ct)
    {
        Require(await StateAsync(observe, A, V1, ct) == a1 && await StateAsync(observe, A, V2, ct) == a2 &&
                await StateAsync(observe, B, V1, ct) == expectedB,
            "Независимый snapshot C8 не подтвердил точные связи/ревизии/квитанции A1/A2/B.");
        await using var counts = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM migo_c7_effect.audit_transition WHERE tenant_id=@tenant AND venue_id=@venue
                 AND booking_id=@booking AND event_version=1 AND event_kind='booking.item_moved')=@count
                AND (SELECT count(*) FROM migo_c7_effect.outbox_event WHERE tenant_id=@tenant AND venue_id=@venue
                 AND booking_id=@booking AND event_version=1 AND event_kind='booking.item_moved')=@count
                AND EXISTS (SELECT FROM migo_c7_effect.audit_transition WHERE tenant_id=@tenant AND venue_id=@venue
                 AND booking_id=@booking AND booking_revision=@revision)
                AND EXISTS (SELECT FROM migo_c7_effect.outbox_event WHERE tenant_id=@tenant AND venue_id=@venue
                 AND booking_id=@booking AND booking_revision=@revision)
                AND EXISTS (SELECT FROM migo_c3_receipt.move_receipt WHERE tenant_id=@tenant AND venue_id=@venue
                 AND principal_id=@actor AND operation='move_booking_item' AND command_key=@key
                 AND booking_id=@booking AND item_id=@item AND resulting_revision=@revision)
            """, observe);
        counts.Parameters.AddWithValue("tenant", B);
        counts.Parameters.AddWithValue("venue", V1);
        counts.Parameters.AddWithValue("booking", Booking);
        counts.Parameters.AddWithValue("revision", expectedB.BookingRevision);
        counts.Parameters.AddWithValue("count", expectedB.Receipts);
        counts.Parameters.AddWithValue("actor", Account);
        counts.Parameters.AddWithValue("key", LostAckKey);
        counts.Parameters.AddWithValue("item", expectedB.Item);
        Require(await counts.ExecuteScalarAsync(ct) is true, "Независимый backend не подтвердил точную квитанцию и audit/outbox после COMMIT.");
    }
}
