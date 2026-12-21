using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Commerce.Api.Authentication;
using Commerce.Domain.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class AuthApiTests(AuthDatabaseFixture fixture)
{
    internal const string SigningKey = "integration-tests-only-signing-key-for-commerce-auth";
    private const string Issuer = "commerce-auth-tests";
    private const string Audience = "commerce-test-client";

    [Theory]
    [InlineData("  ADMIN ", "admin", "Admin")]
    [InlineData("user1", "user1", "Customer")]
    public async Task LoginIssuesUsableTokenAndMeReadsTheAuthenticatedAccount(string input, string username, string role)
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();
        using var response = await Login(client, input, "123456");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var session = Assert.IsType<LoginResponse>(await response.Content.ReadFromJsonAsync<LoginResponse>());
        Assert.Equal(username, session.User.Username);
        Assert.Equal(role, session.User.Role);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(session.AccessToken);
        Assert.Equal(Issuer, jwt.Issuer);
        Assert.Equal(Audience, Assert.Single(jwt.Audiences));
        Assert.Equal(session.User.Id.ToString(), jwt.Subject);
        Assert.Equal(username, jwt.Claims.Single(claim => claim.Type == "unique_name").Value);
        Assert.Equal(role, jwt.Claims.Single(claim => claim.Type == "role").Value);
        Assert.Equal(TimeSpan.FromMinutes(60), jwt.ValidTo - jwt.IssuedAt);
        Assert.Equal(session.ExpiresAt.UtcDateTime, jwt.ValidTo);
        Assert.DoesNotContain(jwt.Claims, claim => claim.Type.Contains("password", StringComparison.OrdinalIgnoreCase));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        var current = await client.GetFromJsonAsync<UserResponse>($"/api/v1/auth/me?userId={Guid.NewGuid()}");
        Assert.Equal(session.User, current);
    }

    [Fact]
    public async Task LoginUsesTheConfiguredExpiration()
    {
        await using var factory = await CreateFactoryAsync(lifetime: 7);
        using var client = factory.CreateClient();
        using var response = await Login(client, "admin", "123456");
        response.EnsureSuccessStatusCode();
        var session = Assert.IsType<LoginResponse>(await response.Content.ReadFromJsonAsync<LoginResponse>());
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(session.AccessToken);
        Assert.Equal(TimeSpan.FromMinutes(7), jwt.ValidTo - jwt.IssuedAt);
    }

    [Theory]
    [InlineData("absent-user", "123456")]
    [InlineData("admin", "wrong-password")]
    [InlineData("user3", "123456")]
    public async Task InvalidCredentialsHaveTheSamePublicError(string username, string password)
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();
        using var response = await Login(client, username, password);

        await AssertProblem(response, HttpStatusCode.Unauthorized, "invalid_credentials");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Invalid credentials.", body.RootElement.GetProperty("title").GetString());
        Assert.False(body.RootElement.TryGetProperty("accessToken", out _));
    }

    [Theory]
    [InlineData("invalid user", "123456", "username")]
    [InlineData("admin", null, "password")]
    public async Task LoginValidatesItsPayload(string username, string? password, string field)
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();
        using var response = await Login(client, username, password);

        await AssertProblem(response, HttpStatusCode.BadRequest, "validation_failed");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("errors").TryGetProperty(field, out _));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("signature")]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("subject")]
    public async Task MeRejectsInvalidOrMissingBearerTokens(string fault)
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();
        if (fault != "missing")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TokenWithFault(fault, factory.AdminId));
        }

        using var response = await client.GetAsync("/api/v1/auth/me");
        await AssertProblem(response, HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Theory]
    [InlineData("admin", "admin", HttpStatusCode.OK)]
    [InlineData("user1", "customer", HttpStatusCode.OK)]
    [InlineData("admin", "customer", HttpStatusCode.Forbidden)]
    [InlineData("user1", "admin", HttpStatusCode.Forbidden)]
    public async Task RolePoliciesEnforceBothRoles(string username, string roleEndpoint, HttpStatusCode expected)
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();
        using var login = await Login(client, username, "123456");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = Assert.IsType<LoginResponse>(await login.Content.ReadFromJsonAsync<LoginResponse>());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        using var response = await client.GetAsync($"/__authorization/{roleEndpoint}");
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task RolePolicyChallengesAnonymousRequests()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/__authorization/admin");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RateLimitsLoginAfterTheConfiguredAttempts()
    {
        await using var factory = await CreateFactoryAsync(permitLimit: 2);
        using var client = factory.CreateClient();
        using var first = await Login(client, "admin", "wrong-password");
        using var second = await Login(client, "user1", "wrong-password");
        using var limited = await Login(client, "admin", "123456");

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        await AssertProblem(limited, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
    }

    [Fact]
    public async Task OpenApiAppliesBearerSecurityOnlyToProtectedOperations()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient();
        using var schema = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var bearer = schema.RootElement.GetProperty("components").GetProperty("securitySchemes").GetProperty("Bearer");
        Assert.Equal("http", bearer.GetProperty("type").GetString());
        Assert.Equal("bearer", bearer.GetProperty("scheme").GetString());
        var routes = schema.RootElement.GetProperty("paths");
        var me = routes.GetProperty("/api/v1/auth/me").GetProperty("get");
        Assert.True(me.GetProperty("security")[0].TryGetProperty("Bearer", out _));
        Assert.True(me.GetProperty("responses").TryGetProperty("401", out _));
        var login = routes.GetProperty("/api/v1/auth/login").GetProperty("post");
        Assert.True(!login.TryGetProperty("security", out var loginSecurity) || loginSecurity.GetArrayLength() == 0);
    }

    private async Task<AuthApiFactory> CreateFactoryAsync(int lifetime = 60, int permitLimit = 20)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await UserDatabase.InitializeAsync(database, new PasswordHasher<UserAccount>(), "Development", true, TimeProvider.System);
        await database.Users.Where(user => user.Username == "user3")
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.IsActive, false));
        var adminId = await database.Users.Where(user => user.Username == "admin").Select(user => user.Id).SingleAsync();
        return new AuthApiFactory(database.Database.GetConnectionString()!, lifetime, permitLimit, adminId);
    }

    private static Task<HttpResponseMessage> Login(HttpClient client, string username, string? password) =>
        client.PostAsJsonAsync("/api/v1/auth/login", new { username, password });

    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, document.RootElement.GetProperty("code").GetString());
    }

    private static string TokenWithFault(string fault, Guid adminId)
    {
        if (fault == "malformed")
        {
            return "malformed-token";
        }

        var now = DateTime.UtcNow;
        var key = fault == "signature" ? "different-key-used-only-by-the-signature-test" : SigningKey;
        var token = new JwtSecurityToken(fault == "issuer" ? "other-issuer" : Issuer,
            fault == "audience" ? "other-audience" : Audience,
            [new Claim("sub", fault == "subject" ? "invalid-guid" : adminId.ToString()), new Claim("role", "Admin")],
            now.AddHours(-1), fault == "expired" ? now.AddMinutes(-1) : now.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public sealed record UserResponse(Guid Id, string Username, string Role);
    public sealed record LoginResponse(string AccessToken, DateTimeOffset ExpiresAt, UserResponse User);

    private sealed class AuthApiFactory(string connectionString, int lifetime, int permitLimit, Guid adminId) : WebApplicationFactory<Program>
    {
        public Guid AdminId { get; } = adminId;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Commerce"] = connectionString,
                ["Jwt:SigningKey"] = SigningKey,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
                ["Jwt:ExpirationMinutes"] = lifetime.ToString(),
                ["LoginRateLimit:PermitLimit"] = permitLimit.ToString()
            }));
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter, TestPolicyRoutes>());
        }
    }

    private sealed class TestPolicyRoutes : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            if (app.ApplicationServices.GetService<IAuthenticationSchemeProvider>() is not null)
            {
                app.Map("/__authorization", branch =>
                {
                    branch.UseRouting();
                    branch.UseAuthentication();
                    branch.UseAuthorization();
                    branch.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/admin", () => "admin").RequireAuthorization("Admin");
                        endpoints.MapGet("/customer", () => "customer").RequireAuthorization("Customer");
                    });
                });
            }

            next(app);
        };
    }
}
