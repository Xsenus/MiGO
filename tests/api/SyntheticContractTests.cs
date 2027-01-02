using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.SyntheticStand;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class SyntheticContractTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Route = "/api/v1/stand/scenarios/";
    private readonly WebApplicationFactory<Program> _factory;

    public SyntheticContractTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("empty")]
    public async Task SyntheticFixturesAreReadOnlyStableAndExplicit(string id)
    {
        using var app = InEnvironment("InternalStand");
        using var client = app.CreateClient();
        using var first = await client.GetAsync(Route + id);
        using var second = await client.GetAsync(Route + id);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/json", first.Content.Headers.ContentType?.MediaType);
        var json = await first.Content.ReadAsStringAsync();
        Assert.Equal(json, await second.Content.ReadAsStringAsync());
        using var payload = JsonDocument.Parse(json);
        Assert.Equal(id, payload.RootElement.GetProperty("id").GetString());
        Assert.Equal(id, payload.RootElement.GetProperty("state").GetString());
        Assert.Equal("synthetic", payload.RootElement.GetProperty("mode").GetString());
        Assert.Equal(new[] { "id", "mode", "state" },
            payload.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray());
    }

    [Theory]
    [InlineData("Unknown?sample=hidden-fixture-value", 400, "invalid_scenario_id")]
    [InlineData("9ready", 400, "invalid_scenario_id")]
    [InlineData("ready%0A", 400, "invalid_scenario_id")]
    [InlineData("a_underscore", 400, "invalid_scenario_id")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefg", 400, "invalid_scenario_id")]
    [InlineData("%D0%BA%D0%BB%D1%83%D0%B1", 400, "invalid_scenario_id")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdef", 404, "scenario_not_found")]
    [InlineData("other", 404, "scenario_not_found")]
    [InlineData("ready-again", 404, "scenario_not_found")]
    public async Task InvalidAndMissingIdsHaveDifferentMachineCodes(string path, int status, string code)
    {
        using var app = InEnvironment("Development");
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        using var response = await client.GetAsync(Route + path);
        await AssertProblem(response, status, code);
    }

    [Fact]
    public async Task FrameworkErrorsKeepTheProblemContractAndAllowHeader()
    {
        using var app = InEnvironment("InternalStand");
        using var client = app.CreateClient();
        using var notFound = await client.GetAsync("/api/v1/no-route?sample=hidden-fixture-value");
        await AssertProblem(notFound, 404, "not_found");
        using var rejected = await client.PostAsync(Route + "ready", null);
        Assert.Contains("GET", rejected.Content.Headers.Allow);
        await AssertProblem(rejected, 405, "method_not_allowed");
    }

    [Fact]
    public async Task BookingWriteIsNotAnHttpEndpointEvenOnInternalStand()
    {
        using var app = InEnvironment("InternalStand");
        using var client = app.CreateClient();

        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        Assert.NotEmpty(endpoints);
        Assert.All(endpoints, endpoint => Assert.Equal(
            new[] { "GET" }, endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods));

        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = openApi.RootElement.GetProperty("paths");
        Assert.NotEmpty(paths.EnumerateObject());
        Assert.All(paths.EnumerateObject(), path => Assert.Equal("get", Assert.Single(path.Value.EnumerateObject()).Name));

        var command = new StandBookingRequest("stand-slot-1");
        foreach (var path in new[] { "/api/v1/bookings", "/api/v1/stand/bookings" })
        {
            using var response = await client.PostAsJsonAsync(path, command);
            await AssertProblem(response, 404, "not_found");
        }

        var web = app.Services.GetRequiredKeyedService<IStandBookingEntry>(
            new StandBookingEntryKey(StandBookingChannel.Web, StandBookingScope.ClubA));
        Assert.Equal(StandBookingStatus.Accepted, web.Submit(command).Status);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("InternalStand")]
    public async Task UnexpectedFailureHasNoExceptionDetailEvenInDevelopment(string environment)
    {
        using var app = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new TestTransport(IPAddress.Loopback, IPAddress.Loopback));
                services.RemoveAll<ISyntheticScenarios>();
                services.AddSingleton<ISyntheticScenarios, ThrowingFixtures>();
            });
        });
        using var client = app.CreateClient();
        using var response = await client.GetAsync(Route + "ready?sample=hidden-fixture-value");
        await AssertProblem(response, 500, "internal_error");
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("InternalStand")]
    public async Task OpenApiMatchesTheRealEndpointAndProblemPayload(string environment)
    {
        using var app = InEnvironment(environment);
        using var client = app.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var root = doc.RootElement;
        Assert.StartsWith("3.1.", root.GetProperty("openapi").GetString());
        Assert.Equal("v1", root.GetProperty("info").GetProperty("version").GetString());
        Assert.False(root.TryGetProperty("servers", out var servers) && servers.GetArrayLength() > 0);

        var paths = root.GetProperty("paths");
        Assert.Equal(Route + "{scenarioId}", Assert.Single(paths.EnumerateObject()).Name);
        var operation = paths.GetProperty(Route + "{scenarioId}").GetProperty("get");
        Assert.Equal("GetSyntheticScenarioV1", operation.GetProperty("operationId").GetString());
        var pathParameter = Assert.Single(operation.GetProperty("parameters").EnumerateArray());
        Assert.Equal("scenarioId", pathParameter.GetProperty("name").GetString());
        Assert.Equal("path", pathParameter.GetProperty("in").GetString());
        Assert.True(pathParameter.GetProperty("required").GetBoolean());
        var inputSchema = pathParameter.GetProperty("schema");
        Assert.Equal(1, inputSchema.GetProperty("minLength").GetInt32());
        Assert.Equal(32, inputSchema.GetProperty("maxLength").GetInt32());
        var pattern = inputSchema.GetProperty("pattern").GetString()!;
        Assert.Matches(pattern, "ready-again");
        Assert.DoesNotMatch(pattern, "ready\n");
        Assert.DoesNotMatch(pattern, "9ready");
        var responses = operation.GetProperty("responses");

        var resultSchema = ResponseSchema(root, responses, "200", "application/json");
        AssertSchemaFields(resultSchema, "id", "mode", "state");
        var fields = resultSchema.GetProperty("properties");
        Assert.Equal(new[] { "empty", "ready" }, EnumValues(root, fields.GetProperty("state")));
        Assert.Equal(new[] { "synthetic" }, EnumValues(root, fields.GetProperty("mode")));

        foreach (var status in new[] { "400", "404", "500" })
        {
            var errorSchema = ResponseSchema(root, responses, status, "application/problem+json");
            AssertSchemaFields(errorSchema, "code", "status", "title", "traceId", "type");
            Assert.Equal("integer", errorSchema.GetProperty("properties").GetProperty("status").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task InternalStandLivenessDoesNotRequirePostgresAndReadinessFailsClosedWithoutSocket()
    {
        using var app = InEnvironment("InternalStand");
        using var client = app.CreateClient();
        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("{\"status\":\"alive\"}", await live.Content.ReadAsStringAsync());
        Assert.True(live.Headers.CacheControl?.NoStore);
        using var ready = await client.GetAsync("/health/ready");
        await AssertProblem(ready, 503, "stand_not_ready");
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task SyntheticApiAndOpenApiAreNotExposedInOtherEnvironments(string environment)
    {
        using var app = InEnvironment(environment);
        using var client = app.CreateClient();
        using var stand = await client.GetAsync(Route + "ready");
        using var schema = await client.GetAsync("/openapi/v1.json");
        await AssertProblem(stand, 404, "not_found");
        await AssertProblem(schema, 404, "not_found");
        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");
        await AssertProblem(live, 404, "not_found");
        await AssertProblem(ready, 404, "not_found");
    }

    [Theory]
    [InlineData("192.0.2.5", "127.0.0.1")]
    [InlineData("127.0.0.1", "192.0.2.5")]
    public async Task BothSurfacesDenyNonLoopbackTransportEvenWithLocalHostHeader(string remote, string local)
    {
        using var app = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("InternalStand");
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(
                new TestTransport(IPAddress.Parse(remote), IPAddress.Parse(local))));
        });
        using var client = app.CreateClient();
        using var stand = await client.GetAsync(Route + "ready");
        using var schema = await client.GetAsync("/openapi/v1.json");
        await AssertProblem(stand, 404, "not_found");
        await AssertProblem(schema, 404, "not_found");
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("InternalStand")]
    [InlineData("Production")]
    public async Task PrivateClubCommandsAreAbsentFromOtherHosts(string environment)
    {
        using var app = InEnvironment(environment);
        using var client = app.CreateClient();
        using var response = await client.PostAsJsonAsync("/local/club", new { actor = "admin" });
        await AssertProblem(response, 404, "not_found");
        using var play = await client.PostAsJsonAsync("/local/club/play", new { actor = "admin" });
        await AssertProblem(play, 404, "not_found");
        using var receipt = await client.PostAsJsonAsync("/local/club/receipt", new { actor = "player" });
        await AssertProblem(receipt, 404, "not_found");
    }

    private WebApplicationFactory<Program> InEnvironment(string environment) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(new TestTransport(IPAddress.Loopback, IPAddress.Loopback)));
        });

    private sealed class TestTransport(IPAddress remote, IPAddress local) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                // TestServer не использует сокет. Реальные IPv4/IPv6 проверяет отдельный Kestrel smoke.
                app.Use((context, proceed) =>
                {
                    context.Connection.LocalIpAddress = local;
                    context.Connection.RemoteIpAddress = remote;
                    return proceed(context);
                });
                next(app);
            };
    }

    private static async Task AssertProblem(HttpResponseMessage response, int status, string code)
    {
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var body = doc.RootElement;
        Assert.Equal("about:blank", body.GetProperty("type").GetString());
        Assert.Equal(status, body.GetProperty("status").GetInt32());
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("traceId").GetString()));
        Assert.Equal(new[] { "code", "status", "title", "traceId", "type" },
            body.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.DoesNotContain("hidden-fixture-value", json, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(ThrowingFixtures), json, StringComparison.Ordinal);
    }

    private static void AssertSchemaFields(JsonElement schema, params string[] fields)
    {
        Assert.Equal(fields, schema.GetProperty("properties").EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(fields, schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).Order());
    }

    private static string[] EnumValues(JsonElement root, JsonElement schema) =>
        ResolveSchema(root, schema).GetProperty("enum").EnumerateArray()
            .Select(value => value.GetString()!).Order().ToArray();

    private static JsonElement ResponseSchema(JsonElement root, JsonElement responses, string status, string mediaType) =>
        ResolveSchema(root, responses.GetProperty(status).GetProperty("content").GetProperty(mediaType).GetProperty("schema"));

    private static JsonElement ResolveSchema(JsonElement root, JsonElement schema)
    {
        if (!schema.TryGetProperty("$ref", out var reference))
        {
            return schema;
        }

        const string prefix = "#/components/schemas/";
        var path = reference.GetString()!;
        Assert.StartsWith(prefix, path);
        return root.GetProperty("components").GetProperty("schemas").GetProperty(path[prefix.Length..]);
    }

    private sealed class ThrowingFixtures : ISyntheticScenarios
    {
        public SyntheticScenario? Find(string id) =>
            throw new InvalidOperationException("hidden-fixture-value");
    }
}
