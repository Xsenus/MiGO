using MiGO.Api.Contracts;

namespace MiGO.Api.Modules.StandHealth;

internal static class StandHealthEndpoints
{
    internal static void MapStandHealth(this WebApplication app)
    {
        // Операционные маршруты не часть v1 бизнес-контракта; всё ещё за loopback-гейтом.
        app.MapGet("/health/live", (HttpContext context) => Status(context, "alive"))
            .ExcludeFromDescription();
        app.MapGet("/health/ready", async (StandPostgres postgres, HttpContext context) =>
            await postgres.IsReady(context.RequestAborted)
                ? Status(context, "ready")
                : ApiProblems.ForStatus(context, StatusCodes.Status503ServiceUnavailable, "stand_not_ready"))
            .ExcludeFromDescription();
    }

    private static IResult Status(HttpContext context, string status)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { status });
    }
}
