using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Schedule.ReadProbe;

// No production registration. These are temporary staff credentials for pre-existing D2
// sessions on this disposable source only. The D5 reader cannot issue a durable session.
internal static class HistoryStaffHost
{
    internal static void Map(WebApplication app, string key, HistoryStaffSessions sessions,
        ServiceHistoryDirectory? directory, CancellationToken ct, ServiceLessonRead? lessons = null,
        ServiceLessonOrder? order = null)
    {
        if ((directory is null) == (lessons is null)) throw new ArgumentException("Expected one private D5 reader.");
        var group = app.MapGroup("/local/club/staff");
        var expected = Encoding.ASCII.GetBytes(key);
        group.AddEndpointFilter(async (context, next) =>
        {
            var req = context.HttpContext.Request;
            if (req.Headers.ContainsKey("Origin") || req.QueryString.HasValue || req.ContentType != "application/json" ||
                req.ContentLength is not (> 0 and <= 192) ||
                !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(req.Headers["X-Club-Key"].ToString())))
                return Results.NotFound();
            try { return await next(context); }
            catch (ClubFailure error)
            {
                return Results.Json(new { error = error.Code }, statusCode: error.Code switch
                {
                    "limit" => 429, "denied" => 403, "invalid" => 400, _ => 503
                });
            }
            catch (JsonException) { return Results.BadRequest(); }
        });

        group.MapPost("", async (HttpContext http) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
            using var json = await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { MaxDepth = 2 }, timeout.Token);
            var body = json.RootElement;
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("action", out var action) ||
                action.ValueKind != JsonValueKind.String) throw new ClubFailure("invalid");
            var handle = ClubStaff.Token(http, ClubStaff.Header);
            HistoryStaffSessions.Ticket ticket;
            if (action.GetString() == "login" && body.EnumerateObject().Count() == 2 &&
                body.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
            {
                ticket = await sessions.LoginAsync(code.GetString(), handle, timeout.Token);
                http.Response.Headers[ClubStaff.Header] = ticket.Handle.ToString("N");
            }
            else if (body.EnumerateObject().Count() == 1 && action.GetString() == "current")
                ticket = await sessions.CurrentAsync(handle, null, timeout.Token);
            else if (body.EnumerateObject().Count() == 1 && action.GetString() == "logout")
            {
                if (!sessions.Logout(handle, ClubStaff.Token(http, ClubStaff.Page))) throw new ClubFailure("denied");
                http.Response.Headers[ClubStaff.Header] = "clear";
                return Results.Json(new { signedIn = false });
            }
            else throw new ClubFailure("invalid");
            if (order?.Partition(ticket) is { } partition)
                return Results.Json(new { signedIn = true, actor = "admin", name = ticket.Staff.Name,
                    view = ticket.View.ToString("N"), lessonPartition = partition.ToString("N"),
                    lessonRecovery = ticket.Recovery.ToString("N") });
            return Results.Json(new { signedIn = true, actor = "admin", name = ticket.Staff.Name,
                view = ticket.View.ToString("N") });
        });

        if (lessons is not null)
        {
            group.MapPost("/lessons", async (HttpContext http) =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
                var token = timeout.Token;
                if (http.Request.Headers.ContainsKey("X-MiGO-Site")) return Results.BadRequest();
                var ticket = await sessions.CurrentAsync(ClubStaff.Token(http, ClubStaff.Header),
                    ClubStaff.Token(http, ClubStaff.Page), token);
                using var body = await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { MaxDepth = 1 }, token);
                var page = await lessons.ReadAsync(ticket.Staff.Actor, ticket.Staff.Venue, body.RootElement, token, ticket.View);
                await sessions.RequireOpenAsync(ticket, token);
                if (page is null)
                    return Results.StatusCode(body.RootElement.GetArrayLength() == 0 ? 503 : 409);
                order?.Reviewed(ticket, page);
                return Results.Json(page);
            });
            if (order is not null)
            {
                // Force the result-producing route overload. A RequestDelegate
                // can discard the IResult and turn a conflict into an empty 200.
                Func<HttpContext, Task<IResult>> submit = http => RunAsync(http, true);
                Func<HttpContext, Task<IResult>> read = http => RunAsync(http, false);
                group.MapPost("/lessons/confirm", submit);
                group.MapPost("/lessons/lookup", read);

                async Task<IResult> RunAsync(HttpContext http, bool confirm)
                {
                    if (http.Request.Headers.ContainsKey("X-MiGO-Site")) return Results.BadRequest();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
                    var token = timeout.Token;
                    var ticket = await sessions.CurrentAsync(ClubStaff.Token(http, ClubStaff.Header),
                        ClubStaff.Token(http, ClubStaff.Page), token);
                    using var body = await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { MaxDepth = 1 }, token);
                    Guid? recovery = null;
                    if (http.Request.Headers.TryGetValue("X-MiGO-Recovery", out var proof))
                    {
                        if (confirm || !Guid.TryParseExact(proof.ToString(), "N", out var id) ||
                            id == Guid.Empty || id.ToString("N") != proof.ToString()) return Results.BadRequest();
                        recovery = id;
                    }
                    var result = await order.RunAsync(ticket, body.RootElement, confirm, token, recovery);
                    await sessions.RequireOpenAsync(ticket, token);
                    return result.Receipt is { } receipt ? Results.Json(receipt)
                        : Results.StatusCode(result.Changed ? 409 : 202);
                }
            }
            return;
        }

        ArgumentNullException.ThrowIfNull(directory);
        group.MapPost("/receipts", async (HttpContext http) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
            var token = timeout.Token;
            var ticket = await sessions.CurrentAsync(ClubStaff.Token(http, ClubStaff.Header),
                ClubStaff.Token(http, ClubStaff.Page), token);
            var actor = ticket.Staff.Actor;
            var tenant = actor.Session.Scope.TenantId;
            var revision = directory.Revision(tenant);
            using var body = await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { MaxDepth = 2 }, token);
            var headers = http.Request.Headers;
            if (!headers.ContainsKey("X-MiGO-Site") && body.RootElement.ValueKind == JsonValueKind.Array &&
                body.RootElement.GetArrayLength() == 0)
            {
                var sites = await directory.ListAsync(actor, token);
                await sessions.RequireOpenAsync(ticket, token);
                return sites is null || revision == 0 || directory.Revision(tenant) != revision
                    ? Results.StatusCode(503) : Results.Json(new { sites });
            }
            var value = headers["X-MiGO-Site"].ToString();
            if (!Guid.TryParseExact(value, "D", out var selection) || selection == Guid.Empty || selection.ToString("D") != value)
                return Results.BadRequest();
            var result = await directory.FindAsync(actor, selection, body.RootElement, token);
            await sessions.RequireOpenAsync(ticket, token);
            if (result is null) return Results.BadRequest();
            if (result.Unavailable) return Results.StatusCode(503);
            // The final D2 verification is asynchronous. A live reorder can also finish
            // during that wait, even if the original receipt was read successfully.
            return Results.Json(revision > 0 && directory.Revision(tenant) == revision ? result : new ServiceHistoryRead.Reply(null));
        });
    }
}
