using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Contracts;
using MiGO.Api.Hosting;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;
using MiGO.Api.Modules.StandHealth;
using MiGO.Api.Modules.SyntheticStand;

var builder = WebApplication.CreateBuilder(args);
var syntheticStand = builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("InternalStand");
var localClub = builder.Environment.IsEnvironment("LocalClub");
if (syntheticStand || localClub)
{
    builder.WebHost.UseUrls(StandAccess.ValidateBinding(builder.Configuration));
    // Не разрешаем дозагрузить Kestrel Endpoints после проверки (включая reload appsettings).
    builder.WebHost.ConfigureKestrel(options =>
        options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false));
}
if (syntheticStand)
    builder.Services.AddSingleton(service => new StandPostgres(service.GetRequiredService<IConfiguration>()));
if (localClub)
    builder.Services.AddLocalClub();
if (builder.Environment.IsEnvironment("InternalStand"))
{
    // Только серверный синтетический ввод. HTTP-маршрут записи намеренно не регистрируется.
    builder.Services.AddStandBookingBoundary();
}
builder.Services.AddSingleton<ISyntheticScenarios, SyntheticScenarios>();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.Converters.Add(
        new JsonStringEnumConverter<ScenarioState>(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    options.SerializerOptions.Converters.Add(
        new JsonStringEnumConverter<ScenarioMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
});
builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "MiGO · внутренний синтетический стенд";
        document.Info.Version = "v1";
        document.Info.Description = "Только учебные сценарии; не расписание, не бронирование и не готовность БД.";
        document.Servers = [];
        return Task.CompletedTask;
    });
});
var app = builder.Build();

app.UseExceptionHandler(errors => errors.Run(context =>
    ApiProblems.ForStatus(context, StatusCodes.Status500InternalServerError).ExecuteAsync(context)));
app.UseStatusCodePages(status =>
    ApiProblems.ForStatus(status.HttpContext, status.HttpContext.Response.StatusCode).ExecuteAsync(status.HttpContext));

// Проверяем транспорт, а не предоставленные прокси значения. Отказ одинаков с отсутствием маршрута.
if (syntheticStand || localClub)
{
    app.Use((context, next) => StandAccess.IsDirectLoopback(context)
        ? next(context)
        : ApiProblems.ForStatus(context, StatusCodes.Status404NotFound).ExecuteAsync(context));
}
if (localClub)
    app.MapLocalClub();
if (syntheticStand)
{
    app.MapStandHealth();
    app.MapOpenApi();
    app.MapGroup("/api/v1/stand").WithGroupName("v1").MapSyntheticScenarios();
}

app.Run();

public partial class Program;
