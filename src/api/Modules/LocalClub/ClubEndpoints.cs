using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal static class ClubEndpoints
{
    private static string Secret(string name)
    {
        if (Environment.GetEnvironmentVariable(name) is not { Length: 64 } value ||
            !value.All(char.IsAsciiHexDigit)) throw new InvalidOperationException("Run the private club launcher.");
        return value;
    }

    internal static void AddLocalClub(this IServiceCollection services)
    {
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = int.Parse(Environment.GetEnvironmentVariable("CLUB_PORT")!),
            Username = "club_runtime", Password = Secret("CLUB_PASSWORD"), Database = "postgres",
            SslMode = SslMode.Disable, MaxPoolSize = 12, Timeout = 4, CommandTimeout = 5
        };
        services.AddSingleton(_ => NpgsqlDataSource.Create(settings.ConnectionString));
        var play = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
        {
            Username = "club_play", Password = Secret("CLUB_PLAY_PASSWORD"), MaxPoolSize = 6
        };
        services.AddKeyedSingleton<NpgsqlDataSource>("play", (_, _) => NpgsqlDataSource.Create(play.ConnectionString));
        var worker = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
        {
            Username = "club_dispatch", Password = Secret("CLUB_WORKER_PASSWORD"), MaxPoolSize = 2
        };
        services.AddKeyedSingleton<NpgsqlDataSource>("dispatch", (_, _) => NpgsqlDataSource.Create(worker.ConnectionString));
        services.AddHostedService<ClubWorker>();
        if (Environment.GetEnvironmentVariable("CLUB_NOTICE_WAIT_MINUTES") is { } threshold)
        {
            if (!int.TryParse(threshold, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var minutes) || minutes < 1)
                throw new InvalidOperationException("Invalid local inbox wait threshold.");
            services.AddHostedService(sp => new NoticeWatch(
                new NoticeQueue(sp.GetRequiredKeyedService<NpgsqlDataSource>("dispatch"), 1, 1),
                minutes, sp.GetRequiredService<ILogger<NoticeWatch>>()));
        }
        services.AddSingleton(new ClubSignIn(TimeProvider.System));
        var staff = new ClubStaff();
        services.AddSingleton(staff);
        if (staff.Enabled)
        {
            if (staff.Channels)
            {
                foreach (var (role,secret) in new[] {
                    ("channel_writer","CLUB_WRITER_PASSWORD"), ("channel_consent","CLUB_CONSENT_PASSWORD") })
                {
                    var db = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
                    {
                        Username = role, Password = Secret(secret), MaxPoolSize = 3
                    };
                    services.AddKeyedSingleton<NpgsqlDataSource>(role, (_, _) => NpgsqlDataSource.Create(db.ConnectionString));
                }
            }
            var login = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            {
                Username = "club_login", Password = Secret("CLUB_LOGIN_PASSWORD"), MaxPoolSize = 3
            };
            services.AddKeyedSingleton<NpgsqlDataSource>("login", (_, _) => NpgsqlDataSource.Create(login.ConnectionString));
        }
        services.AddSingleton<ClubStore>();
    }

    internal static void MapLocalClub(this WebApplication app)
    {
        var key = Encoding.ASCII.GetBytes(Secret("CLUB_KEY"));
        // Public identifier for this disposable run. Never use as a credential.
        var run = Guid.NewGuid();
        var routes = app.MapGroup("/local/club");
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var req = http.Request;
            http.Response.Headers.CacheControl = "no-store";
            if (req.Headers.ContainsKey("Origin") || !CryptographicOperations.FixedTimeEquals(key,
                    Encoding.UTF8.GetBytes(req.Headers["X-Club-Key"].ToString())))
            {
                http.Response.ContentLength = 0;
                return Results.NotFound();
            }
            if (!req.HasJsonContentType() || req.ContentLength is not (>= 1 and <= 4096))
                return Results.Json(new { error = "invalid" }, statusCode: 400);
            return await next(context);
        });
        var staff = app.Services.GetRequiredService<ClubStaff>();
        if (staff.Enabled)
            routes.MapPost("/coach-pay", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.CoachPay(http,run,ct)).ExcludeFromDescription();
        if (staff.Enabled)
            routes.MapPost("/staff", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.Staff(http,staff,http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login"),ct))
                .ExcludeFromDescription();
        if (staff.Enabled)
            routes.MapPost("/staff/notice", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.ReviewNotice(http,run,ct)).ExcludeFromDescription();
        if (staff.Enabled)
            routes.MapPost("/staff/dispute", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.Dispute(http,run,ct)).ExcludeFromDescription();
        routes.MapPost("/receipt", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.OriginalReceipt(http,run,ct,client:true)).ExcludeFromDescription();
        if (staff.Enabled)
            routes.MapPost("/staff/receipt", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.OriginalReceipt(http,run,ct)).ExcludeFromDescription();
        if (staff.Enabled)
            routes.MapPost("/staff/history", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.StaffHistory(http,run,ct)).ExcludeFromDescription();
        if (staff.Enabled && staff.Linked)
        {
            routes.MapPost("/staff/reissue", (HttpContext http, CancellationToken ct) =>
                ClubStore.StaffReissue(http,staff,http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login"),ct))
                .ExcludeFromDescription();
            routes.MapPost("/staff/devices", (HttpContext http, CancellationToken ct) =>
                ClubStore.StaffDevices(http,staff,http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login"),ct))
                .ExcludeFromDescription();
        }
        if (staff.Enabled && staff.Channels)
            routes.MapPost("/staff/links", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.MessengerLinks(http,ct)).ExcludeFromDescription();
        if (staff.Enabled && staff.SupportsRemoval)
        {
            if (staff.Approvals is { } approvals)
            {
                routes.MapPost("/staff/recovery/approve", (HttpContext http,ClubStore store,CancellationToken ct) =>
                    store.ApproveRecovery(http,approvals,ct)).ExcludeFromDescription();
                if (approvals.HasClients)
                {
                    routes.MapPost("/staff/channel/client", (HttpContext http,ClubStore store,CancellationToken ct) =>
                        store.WithLogin(channel=>store.ClientSignIn(http,approvals,channel,
                            http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login"),ct),ct))
                        .ExcludeFromDescription();
                    routes.MapPost("/staff/links/approve", (HttpContext http,ClubStore store,CancellationToken ct) =>
                        store.ApproveLinkIntent(http,approvals,ct)).ExcludeFromDescription();
                    routes.MapPost("/staff/recovery/client", (HttpContext http,ClubStore store,CancellationToken ct) =>
                        store.ClientRecovery(http,staff,approvals,
                            http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login"),ct))
                        .ExcludeFromDescription();
                }
            }
            routes.MapPost("/staff/recovery", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.StaffRecovery(http,staff,http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login"),ct))
                .ExcludeFromDescription();
            routes.MapPost("/staff/channel/settings", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.StaffLoginSettings(http,ct)).ExcludeFromDescription();
            routes.MapPost("/staff/channel/request", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.WithLogin(channel=>ClubStore.PairChannel(http,channel,ct),ct)).ExcludeFromDescription();
            if (staff.Approvals is not { HasClients:true })
                routes.MapPost("/staff/channel/start", (HttpContext http, ClubStore store, CancellationToken ct) =>
                    store.WithLogin(channel=>store.StartChannelSignIn(http,channel,ct),ct)).ExcludeFromDescription();
            routes.MapPost("/staff/channel", (HttpContext http, ClubStore store, CancellationToken ct) =>
                store.WithLogin(channel=>store.Staff(http,staff,
                    http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("login"),ct,channel),ct))
                .ExcludeFromDescription();
        }
        // Only the legacy disposable demo uses the following two fixture sessions.
        var owner = Guid.ParseExact(Environment.GetEnvironmentVariable("CLUB_OWNER_SESSION")!, "N");
        var admin = Guid.ParseExact(Environment.GetEnvironmentVariable("CLUB_ADMIN_SESSION")!, "N");
        if (owner == Guid.Empty || admin == Guid.Empty || owner == admin)
            throw new InvalidOperationException("Run the private club launcher.");
        routes.MapPost("/tariffs", (HttpContext http, ClubStore store, CancellationToken ct) =>
            // The synthetic role switcher grants no access to a second site.
            store.Tariffs(http, actor => staff.Enabled
                ? new TariffAccess(ClubSite.Home,actor,run,ClubStaff.Token(http,ClubStaff.Header),ClubStaff.Token(http,ClubStaff.Page))
                : actor switch
            {
                "owner" => new TariffAccess(ClubSite.Home,actor,run,owner),
                "admin" => new TariffAccess(ClubSite.Home,actor,run,admin),
                _ => null
            }, ct)).ExcludeFromDescription();
        routes.MapPost("/channels", (HttpContext http, ClubStore store, CancellationToken ct) =>
            store.Channels(http, run, ct)).ExcludeFromDescription();
        routes.MapPost("/people", (HttpContext http, ClubStore store, ClubSignIn auth, CancellationToken ct) =>
            store.People(http, auth, run, ct)).ExcludeFromDescription();
        routes.MapPost("/options", (HttpContext http, ClubStore store, ClubSignIn auth, CancellationToken ct) =>
            store.Options(http, auth, run, ct)).ExcludeFromDescription();
        routes.MapPost("/report", ClubReports.Read).ExcludeFromDescription();
        routes.MapPost("/lines", (HttpContext http, CancellationToken ct) =>
            ClubStore.Lines(http, http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("play"), run, ct))
            .ExcludeFromDescription();
        routes.MapPost("/play", (HttpContext http, CancellationToken ct) =>
            ClubStore.Play(http, http.RequestServices.GetRequiredKeyedService<NpgsqlDataSource>("play"), run, ct))
            .ExcludeFromDescription();
        routes.MapPost("", async (HttpContext http, ClubStore store, CancellationToken ct) =>
        {
            var req = http.Request;
            ClubRequest? input;
            try { input = await req.ReadFromJsonAsync<ClubRequest>(ct); }
            catch (JsonException) { return Results.Json(new { error = "invalid" }, statusCode: 400); }
            if (input?.Actor is not ("player" or "guest" or "admin" or "coach"))
                return Results.Json(new { error = "denied" }, statusCode: 403);
            if (input.Command is not null && input.Lookup is not null ||
                input.RequireClient && input.Actor is not ("player" or "guest"))
                return Results.Json(new { error = "invalid" }, statusCode: 400);
            var cmd = input.Command ?? input.Lookup;
            bool lookup = input.Lookup is not null;
            try
            {
                ClubResult? result = null;
                string? error = null;
                try
                {
                    if (cmd is not null)
                    {
                        if (input.Run != run) error = "reset";
                        else result = await store.Execute(http, input.Actor, cmd, lookup, ct, input.RequireClient);
                    }
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ExclusionViolation)
                {
                    error = "busy";
                }
                catch (ClubFailure ex) when (ex.Code is "stale" or "busy") { error = ex.Code; }
                var calendar = await store.Calendar(http, input.Actor, ct, input.RequireClient);
                if (error is null && result?.ReceiptPrice is { } receiptPrice)
                    return Results.Json(new { run, key = cmd?.Key, lookup, result, receiptPrice, calendar });
                return error is null
                    ? Results.Json(new { run, key = cmd?.Key, lookup, result, calendar })
                    : Results.Json(new { run, key = cmd?.Key, lookup, error, calendar }, statusCode: 409);
            }
            catch (ClubFailure ex) when (ex.Code == "inconsistent")
            {
                return Results.Json(new { error = "unavailable" }, statusCode: 503);
            }
            catch (ClubFailure ex)
            {
                return Results.Json(new { error = ex.Code }, statusCode: ex.Code == "denied" ? 403 : 400);
            }
            catch (NpgsqlException)
            {
                return Results.Json(new { error = "unavailable" }, statusCode: 503);
            }
        }).ExcludeFromDescription();
    }
}
