using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Commerce.Api.Authentication;
using Commerce.Domain.Users;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;


namespace Commerce.IntegrationTests;

internal sealed class CatalogTestHost(string connectionString, int maxPageSize, string? redis, DateTimeOffset? purchaseTime) : WebApplicationFactory<Program>
{
    public string DatabaseConnectionString => connectionString;
    public const string PublicCatalog = "/api/v1";
    public const string AdminCatalog = "/api/v1/admin";
    public const string Categories = AdminCatalog + "/categories";
    public const string Products = AdminCatalog + "/products";

    public static async Task<CatalogTestHost> StartAsync(AuthDatabaseFixture fixture, int maxPageSize = 100, string? redis = null, DateTimeOffset? purchaseTime = null)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await UserDatabase.InitializeAsync(database, new PasswordHasher<UserAccount>(), "Development", true, TimeProvider.System);
        return new CatalogTestHost(database.Database.GetConnectionString()!, maxPageSize, redis, purchaseTime);
    }

    public async Task<HttpClient> SignInAsync(string username = "admin")
    {
        var client = CreateClient();
        await SignInAsync(client, username);
        return client;
    }

    internal static async Task SignInAsync(HttpClient client, string username)
    {
        using var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username, password = "123456" });
        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("accessToken").GetString());
    }

    public static async Task<CatalogResponse> CreateCategory(HttpClient client, string name = "Dresses", string slug = "dresses") =>
        await Read(await client.PostAsJsonAsync(Categories, new { name, slug, isActive = true }), HttpStatusCode.Created);

    public static async Task<CatalogResponse> CreateProduct(HttpClient client, Guid categoryId, string name = "Linen Midi",
        bool isActive = true, object? attributes = null) =>
        await Read(await client.PostAsJsonAsync(Products,
            ProductBody(categoryId, name, isActive, attributes)), HttpStatusCode.Created);

    public static object ProductBody(Guid categoryId, string name, bool isActive = true, object? attributes = null) =>
        new { categoryId, name, description = "A breathable summer piece", isActive, attributes = attributes ?? new { material = "Linen" } };

    public static object VariantBody(string sku, decimal price = 39.90m, bool isActive = true, object? attributes = null) =>
        new { sku, name = "Standard cut", price, isActive, attributes = attributes ?? new { size = "M", color = "Navy" } };

    public static Task<HttpResponseMessage> Update(HttpClient client, string url, object body, string? version) =>
        Send(client, HttpMethod.Put, url, body, version);

    public static Task<HttpResponseMessage> Delete(HttpClient client, string url, string? version) =>
        Send(client, HttpMethod.Delete, url, null, version);

    public static async Task<CatalogResponse> Read(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using (response)
        {
            if (response.StatusCode != expected && response.Headers.TryGetValues("X-Test-Authentication-Failure", out var failures))
            {
                Console.WriteLine($"JWT validation failure: {string.Join(", ", failures)}");
            }
            Assert.Equal(expected, response.StatusCode);
            return new CatalogResponse(await response.Content.ReadFromJsonAsync<JsonElement>(), response.Headers.ETag?.ToString());
        }
    }

    public static async Task Problem(HttpResponseMessage response, HttpStatusCode expected, string code)
    {
        var result = await Read(response, expected);
        Assert.Equal(code, result.Body.GetProperty("code").GetString());
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string url, object? body, string? version)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", version);
        return await client.SendAsync(request);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureServices(services => services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Events.OnChallenge = context =>
            {
                if (context.AuthenticateFailure is { } failure)
                {
                    context.Response.Headers["X-Test-Authentication-Failure"] = failure.GetType().Name;
                }
                return Task.CompletedTask;
            };
        }));
        if (purchaseTime is { } timestamp)
        {
            builder.ConfigureServices(services => services.AddKeyedSingleton<TimeProvider>("Purchase", new FixedClock(timestamp)));
        }
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Commerce"] = connectionString,
            ["Jwt:SigningKey"] = AuthApiTests.SigningKey,
            ["Catalog:MaxPageSize"] = maxPageSize.ToString(),
            ["Redis:ConnectionString"] = redis ?? "127.0.0.1:1",
            ["RabbitMq:Host"] = "127.0.0.1",
            ["RabbitMq:Port"] = "1"
        }));
    }
    private sealed class FixedClock(DateTimeOffset timestamp) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => timestamp;
    }
}


internal sealed record CatalogResponse(JsonElement Body, string? ETag)
{
    public Guid Id => Body.GetProperty("id").GetGuid();
}
