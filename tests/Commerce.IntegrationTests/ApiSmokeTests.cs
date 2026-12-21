using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Commerce.IntegrationTests;

[Collection(InfrastructureCollection.Name)]
public sealed class ApiSmokeTests(InfrastructureFixture infrastructure)
{
    [Fact]
    public async Task ApiStartsAndReportsHealthyWithRealDependencies()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        await AssertStatus(client, "/health/live", HttpStatusCode.OK, "Healthy");
        await AssertStatus(client, "/health/ready", HttpStatusCode.OK, "Healthy");
    }

    [Theory]
    [InlineData("Redis:ConnectionString", "127.0.0.1:1", HttpStatusCode.OK, "Degraded")]
    [InlineData("RabbitMq:Port", "1", HttpStatusCode.OK, "Degraded")]
    [InlineData("ConnectionStrings:Commerce", "Host=127.0.0.1;Port=1;Username=commerce;Timeout=1",
        HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    public async Task ReadinessDistinguishesDependencyFailures(string key, string value, HttpStatusCode code, string status)
    {
        await using var factory = CreateFactory(overrideKey: key, overrideValue: value);
        using var client = factory.CreateClient();

        await AssertStatus(client, "/health/live", HttpStatusCode.OK, "Healthy");
        await AssertStatus(client, "/health/ready", code, status);
    }

    [Fact]
    public async Task DevelopmentPublishesPrometheusMetrics()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        await AssertStatus(client, "/health/live", HttpStatusCode.OK, "Healthy");

        using var response = await client.GetAsync("/metrics");

        response.EnsureSuccessStatusCode();
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("http_server_request_duration", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ProductionDoesNotPublishDevelopmentDiagnostics()
    {
        await using var factory = CreateFactory("Production");
        using var client = factory.CreateClient();

        using var metrics = await client.GetAsync("/metrics");
        using var openApi = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.NotFound, metrics.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, openApi.StatusCode);
    }

    private WebApplicationFactory<Program> CreateFactory(
        string environment = "Development", string? overrideKey = null, string? overrideValue = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(webHost =>
        {
            webHost.UseEnvironment(environment);
            webHost.ConfigureAppConfiguration((_, builder) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Commerce"] = infrastructure.Postgres.GetConnectionString(),
                    ["Jwt:SigningKey"] = AuthApiTests.SigningKey,
                    ["Redis:ConnectionString"] = infrastructure.Redis.GetConnectionString(),
                    ["RabbitMq:Host"] = infrastructure.RabbitMq.Hostname,
                    ["RabbitMq:Port"] = infrastructure.RabbitMq.GetMappedPublicPort(5672).ToString(),
                    ["RabbitMq:Username"] = InfrastructureFixture.BrokerUsername,
                    ["RabbitMq:Password"] = InfrastructureFixture.BrokerPassword
                };
                if (overrideKey is not null)
                {
                    settings[overrideKey] = overrideValue;
                }

                builder.AddInMemoryCollection(settings);
            });
        });
    }

    private static async Task AssertStatus(HttpClient client, string path, HttpStatusCode code, string status)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(code, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(status, document.RootElement.GetProperty("status").GetString());
    }
}
