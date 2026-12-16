using Microsoft.AspNetCore.WebUtilities;

namespace MiGO.Api.Contracts;

internal sealed record ApiProblem(string Type, string Title, int Status, string Code, string TraceId);

internal static class ApiProblems
{
    internal const string MediaType = "application/problem+json";

    internal static IResult ForStatus(HttpContext context, int status, string? code = null)
    {
        // Не копируем исключение, маршрут, query или заголовки в ответ.
        var reason = ReasonPhrases.GetReasonPhrase(status);
        code ??= status switch
        {
            StatusCodes.Status400BadRequest => "bad_request",
            StatusCodes.Status404NotFound => "not_found",
            StatusCodes.Status405MethodNotAllowed => "method_not_allowed",
            StatusCodes.Status500InternalServerError => "internal_error",
            _ => "http_error"
        };

        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(
            new ApiProblem("about:blank", reason.Length == 0 ? "HTTP Error" : reason, status, code,
                context.TraceIdentifier),
            contentType: MediaType,
            statusCode: status);
    }
}
