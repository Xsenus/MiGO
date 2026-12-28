using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Npgsql;
using static MiGO.Schedule.ReadProbe.StandReceiptHost;

namespace MiGO.Schedule.ReadProbe;

internal static partial class DurableBookingConfirmProof
{
    private const string ConfirmPath = "/_proof/confirm";
    private const string LookupPath = "/_proof/confirmation-status";
    private static readonly Counts FinalCounts = new(3,3,5,5,3,3,3);

    private static string NewTicket() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static async Task<string?> ReadTicketAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.Headers.TryGetValue(ProofHeader, out var keys) || keys.Count != 1 ||
            request.ContentLength != 2 || request.Headers.ContainsKey("Transfer-Encoding"))
            return null;
        var body = new byte[2];
        await request.Body.ReadExactlyAsync(body, ct);
        return body.AsSpan().SequenceEqual("{}"u8) ? keys[0] : null;
    }

    // Only the test driver sees the original result. No response bytes or receipt reach the interrupted client.
    private static async Task<ConfirmBookingReceipt> LoseReplyAsync(PostgresBookingConfirm api,
        VerifiedVenueCalendarContext context, ConfirmBookingCommand command, NpgsqlConnection observer,
        int writerPid, CancellationToken ct)
    {
        var native = new StandNativeRequestAbort();
        var committed = new TaskCompletionSource<ConfirmBookingReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = NewTicket();
        int claimed = 0;
        await using var app = CreateReceiptProofHost();
        app.MapPost(ConfirmPath, async (HttpContext http) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
            if (await ReadTicketAsync(http.Request, timeout.Token) != token || Interlocked.Exchange(ref claimed, 1) != 0)
                return Reject();

            bool canceledAfterCommit = false;
            try
            {
                native.Bind(http.RequestAborted);
                bool observed = false;
                var result = await api.ConfirmObservedAsync(context, command, timeout.Token, (attempt, _) =>
                {
                    Require(!observed && attempt.BackendPid == writerPid && writerPid != observer.ProcessID,
                        "D4 не наблюдал отдельную попытку подтверждения B.");
                    observed = true;
                    return ValueTask.CompletedTask;
                });
                if (!observed || result is not { Phase: ConfirmBookingPhase.Committed,
                        Result.Status: ConfirmBookingStatus.Confirmed, Result.Receipt: { } stored } ||
                    http.Response.HasStarted || native.IsRequested)
                    return Reject();

                committed.SetResult(stored);
                await Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token);
            }
            catch (OperationCanceledException) when (native.IsRequested && !ct.IsCancellationRequested)
            {
                canceledAfterCommit = committed.Task.IsCompletedSuccessfully && !http.Response.HasStarted;
            }
            finally
            {
                finished.TrySetResult(canceledAfterCommit);
            }
            return Results.Empty;
        });
        app.MapFallback(() => Reject());
        await app.StartAsync(ct);
        try
        {
            var address = ReceiptProofAddress(app);
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, address.Port, ct);
            using var wire = new NetworkStream(socket, ownsSocket: false);
            var request = Encoding.ASCII.GetBytes($"POST {ConfirmPath} HTTP/1.1\r\nHost: 127.0.0.1:{address.Port}\r\n" +
                $"{ProofHeader}: {token}\r\nContent-Length: 2\r\n\r\n{{}}");
            await wire.WriteAsync(request, ct);
            Require(await Task.WhenAny(committed.Task, finished.Task).WaitAsync(ct) == committed.Task,
                "D4 HTTP завершился до подтверждения.");
            var expected = await committed.Task;
            await RequireCommittedPairAsync(observer, expected, command, ct);
            Require(!native.IsRequested && !finished.Task.IsCompleted &&
                    socket.Available == 0 && !socket.Poll(0, SelectMode.SelectRead),
                "До обрыва D4 получены байты HTTP, EOF или преждевременная отмена.");
            socket.LingerState = new(true, 0);
            socket.Dispose();
            await native.WaitAsync(ct);
            Require(await finished.Task.WaitAsync(ct), "D4 не получил RequestAborted до начала ответа.");
            await RequireCommittedPairAsync(observer, expected, command, ct);
            return expected;
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await app.StopAsync(stop.Token);
        }
    }

    private static async Task RequireCommittedPairAsync(NpgsqlConnection observer, ConfirmBookingReceipt receipt,
        ConfirmBookingCommand command, CancellationToken ct)
    {
        Require(await SnapshotAsync(observer, ct) == FinalCounts, "D4 после фиксации изменилось число фактов.");
        await CheckExactAsync(observer, B, receipt, command, ct);
        await using var query = new NpgsqlCommand("""
            SELECT count(*)=1 AND bool_and(r.xmin=a.xmin AND a.xmin=o.xmin AND a.recorded_at=o.recorded_at)
            FROM migo_d4_confirm.receipt r
            JOIN migo_d4_effect.audit_transition a USING (tenant_id,venue_id,booking_id,snapshot_id)
            JOIN migo_d4_effect.outbox_event o USING (tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version)
            WHERE (r.tenant_id,r.venue_id,r.booking_id,r.snapshot_id)=(@tenant,@venue,@booking,@snapshot)
              AND a.event_kind='booking.confirmed' AND a.event_version=1
            """, observer);
        query.Parameters.AddWithValue("tenant", B);
        query.Parameters.AddWithValue("venue", receipt.Venue);
        query.Parameters.AddWithValue("booking", receipt.Booking);
        query.Parameters.AddWithValue("snapshot", receipt.Snapshot);
        Require(await query.ExecuteScalarAsync(ct) is true, "D4 нет пары аудит/событие в транзакции квитанции B.");
    }

    private sealed record LookupTicket(VerifiedVenueCalendarContext Context, ConfirmBookingCommand Original)
    {
        internal TaskCompletionSource<ConfirmationLookupResult> Outcome { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // A second host has only the lookup interface. Neither client nor handler gets the original result.
    private static async Task RecoverOverHttpAsync(IBookingConfirmationLookup lookup,
        VerifiedVenueCalendarContext live, VerifiedVenueCalendarContext revoked, ConfirmBookingCommand original,
        ConfirmBookingReceipt expected, CancellationToken ct)
    {
        var pending = new ConcurrentDictionary<string, LookupTicket>(StringComparer.Ordinal);
        await using var app = CreateReceiptProofHost();
        app.MapPost(LookupPath, async (HttpContext http) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
            var token = await ReadTicketAsync(http.Request, timeout.Token);
            if (token is null || !pending.TryRemove(token, out var ticket))
                return Reject();
            var outcome = await lookup.LookupAsync(ticket.Context, ticket.Original, timeout.Token);
            ticket.Outcome.SetResult(outcome);
            return outcome.Status switch
            {
                ConfirmationLookupStatus.Confirmed => Results.Json(new { status = "confirmed" }),
                ConfirmationLookupStatus.Indeterminate => Results.Json(new { code = "write_unknown" }, statusCode: 503),
                _ => Reject(),
            };
        });
        app.MapFallback(() => Reject());
        await app.StartAsync(ct);
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = ReceiptProofAddress(app),
            };

            async Task SendAsync(string key, HttpStatusCode expectedCode, string expectedBody)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, LookupPath)
                {
                    Content = new StringContent("{}", Encoding.ASCII, "application/json"),
                };
                request.Headers.Add(ProofHeader, key);
                using var response = await client.SendAsync(request, ct);
                Require(response.StatusCode == expectedCode && response.Headers.CacheControl?.NoStore is true &&
                        response.Content.Headers.ContentType?.MediaType == "application/json" &&
                        await response.Content.ReadAsStringAsync(ct) == expectedBody, "Неожиданный ответ сверки D4.");
            }

            async Task<string> ExpectAsync(LookupTicket ticket, ConfirmationLookupStatus status)
            {
                var key = NewTicket();
                Require(pending.TryAdd(key, ticket), "Повтор одноразового запроса D4.");
                var (code, body) = status switch
                {
                    ConfirmationLookupStatus.Confirmed => (HttpStatusCode.OK, """{"status":"confirmed"}"""),
                    ConfirmationLookupStatus.Indeterminate => (HttpStatusCode.ServiceUnavailable, """{"code":"write_unknown"}"""),
                    _ => (HttpStatusCode.NotFound, """{"code":"write_unavailable"}"""),
                };
                await SendAsync(key, code, body);
                // A generic middleware 503 or 404 is not a successful lookup.
                Require(ticket.Outcome.Task.IsCompletedSuccessfully && !pending.ContainsKey(key),
                    "D4 сверка не завершена приложением.");
                var result = await ticket.Outcome.Task;
                Require(result.Status == status && result.Receipt ==
                        (status == ConfirmationLookupStatus.Confirmed ? expected : (ConfirmBookingReceipt?)null),
                    "Сверка D4 выдала не ту квитанцию.");
                return key;
            }

            var consumed = await ExpectAsync(new(live, original), ConfirmationLookupStatus.Confirmed);
            await SendAsync(consumed, HttpStatusCode.NotFound, """{"code":"write_unavailable"}""");
            await ExpectAsync(new(revoked, original), ConfirmationLookupStatus.Unavailable);
            await ExpectAsync(new(live, original with { Venue = A2 }), ConfirmationLookupStatus.Unavailable);
            await ExpectAsync(new(live, original with { Key = "fixture-d4-unknown" }), ConfirmationLookupStatus.Indeterminate);
            var changed = original with { Court = original.Court with { After = original.Court.After + 1 } };
            await ExpectAsync(new(live, changed), ConfirmationLookupStatus.Indeterminate);
            await ExpectAsync(new(live, original), ConfirmationLookupStatus.Confirmed);
            Require(pending.IsEmpty, "Остались неиспользованные запросы сверки D4.");
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await app.StopAsync(stop.Token);
        }
    }
}
