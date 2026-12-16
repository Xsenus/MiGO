using System.Text.RegularExpressions;
using Microsoft.OpenApi;
using MiGO.Api.Contracts;

namespace MiGO.Api.Modules.SyntheticStand;

internal static partial class SyntheticEndpoints
{
    private const int IdMinLength = 1;
    private const int IdMaxLength = 32;
    private const string IdPattern = @"^[a-z][a-z0-9-]*(?![\s\S])";

    [GeneratedRegex(IdPattern, RegexOptions.CultureInvariant)]
    private static partial Regex ScenarioIdentifier();

    internal static RouteGroupBuilder MapSyntheticScenarios(this RouteGroupBuilder stand)
    {
        stand.MapGet("/scenarios/{scenarioId}", ReadScenario)
            .WithName("GetSyntheticScenarioV1")
            .WithTags("SyntheticStand")
            .WithSummary("Читает один заранее заданный учебный сценарий")
            .WithDescription("Доступны ready и empty. Не создаёт запись и не проверяет БД.")
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                if (operation.Parameters?.Single(parameter => parameter.Name == "scenarioId").Schema is OpenApiSchema schema)
                {
                    schema.MinLength = IdMinLength;
                    schema.MaxLength = IdMaxLength;
                    schema.Pattern = IdPattern;
                }

                return Task.CompletedTask;
            })
            .Produces<SyntheticScenario>()
            .Produces<ApiProblem>(StatusCodes.Status400BadRequest, ApiProblems.MediaType)
            .Produces<ApiProblem>(StatusCodes.Status404NotFound, ApiProblems.MediaType)
            .Produces<ApiProblem>(StatusCodes.Status500InternalServerError, ApiProblems.MediaType);

        return stand;
    }

    private static IResult ReadScenario(string scenarioId, ISyntheticScenarios scenarios, HttpContext context)
    {
        if (scenarioId.Length is < IdMinLength or > IdMaxLength || !ScenarioIdentifier().IsMatch(scenarioId))
        {
            return ApiProblems.ForStatus(context, StatusCodes.Status400BadRequest, "invalid_scenario_id");
        }

        var scenario = scenarios.Find(scenarioId);
        return scenario is not null
            ? Results.Ok(scenario)
            : ApiProblems.ForStatus(context, StatusCodes.Status404NotFound, "scenario_not_found");
    }
}
