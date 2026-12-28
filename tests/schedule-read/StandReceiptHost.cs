using System.Net;
using MiGO.Api.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MiGO.Schedule.ReadProbe;

internal static class StandReceiptHost
{
    internal const string ProofHeader = "X-MiGO-Proof";

    internal static WebApplication CreateReceiptProofHost()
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

    internal static Uri ReceiptProofAddress(WebApplication app)
    {
        var listeners = app.Urls.ToArray();
        if (!(listeners.Length == 1 && Uri.TryCreate(listeners[0], UriKind.Absolute, out var bound) &&
                bound.Scheme == Uri.UriSchemeHttp && bound.Host == IPAddress.Loopback.ToString() &&
                bound.Port > 0 && bound.AbsolutePath == "/" && bound.Query.Length == 0 &&
                bound.UserInfo.Length == 0 && bound.Fragment.Length == 0))
            throw new InvalidOperationException("Ожидался один listener HTTP на 127.0.0.1.");
        return new Uri(listeners[0]);
    }

    internal static IResult Reject() => Results.Json(new { code = "write_unavailable" }, statusCode: 404);
}
