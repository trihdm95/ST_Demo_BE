using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Commerce.Domain.Users;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Authentication;

internal static class AuthenticationEndpoints
{
    public const string MeterName = "Commerce.Authentication";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> LoginAttempts = Meter.CreateCounter<long>("commerce.auth.login.attempts");

    public static void MapCommerceAuthentication(this IEndpointRouteBuilder endpoints)
    {
        var auth = endpoints.MapGroup("/api/v1/auth").WithTags("Authentication");

        auth.MapPost("/login", Login)
            .AllowAnonymous()
            .RequireRateLimiting(AuthenticationSetup.LoginPolicy)
            .Produces<LoginResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        auth.MapGet("/me", CurrentUser)
            .RequireAuthorization(policy => policy.RequireRole(nameof(UserRole.Admin), nameof(UserRole.Customer)))
            .Produces<UserResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }

    public static void RecordLoginOutcome(string outcome)
    {
        LoginAttempts.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        Activity.Current?.SetTag("auth.outcome", outcome);
    }

    private static async Task<IResult> Login(LoginRequest request, CommerceDbContext database,
        PasswordAuthentication authentication, JwtTokens tokens, HttpResponse response, CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        var username = UserAccount.NormalizeUsername(request.Username);
        var errors = new Dictionary<string, string[]>();
        if (username is null)
        {
            errors["username"] = ["Use 1 to 64 ASCII letters, digits, dots, underscores, or hyphens."];
        }

        if (request.Password is null || request.Password.Length is < 1 or > 256)
        {
            errors["password"] = ["Enter a password between 1 and 256 characters."];
        }

        if (errors.Count > 0)
        {
            RecordLoginOutcome("invalid_request");
            return Results.ValidationProblem(errors);
        }

        var user = await database.Users.AsNoTracking().SingleOrDefaultAsync(account => account.Username == username,
            cancellationToken);
        if (!authentication.Verify(user, request.Password!))
        {
            RecordLoginOutcome("invalid_credentials");
            return Results.Problem(title: "Invalid credentials.", statusCode: StatusCodes.Status401Unauthorized,
                extensions: new Dictionary<string, object?> { ["code"] = "invalid_credentials" });
        }

        var (accessToken, expiresAt) = tokens.Issue(user);
        RecordLoginOutcome("success");
        return Results.Ok(new LoginResponse(accessToken, expiresAt, new UserResponse(user.Id, user.Username, user.Role.ToString())));
    }

    private static async Task<IResult> CurrentUser(ClaimsPrincipal principal, CommerceDbContext database,
        HttpResponse response, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id))
        {
            return Results.Unauthorized();
        }

        var user = await database.Users.AsNoTracking().Where(account => account.Id == id && account.IsActive)
            .Select(account => new { account.Id, account.Username, account.Role }).SingleOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        response.Headers.CacheControl = "no-store";
        return Results.Ok(new UserResponse(user.Id, user.Username, user.Role.ToString()));
    }

    private sealed record LoginRequest(string? Username, string? Password);
    private sealed record UserResponse(Guid Id, string Username, string Role);
    private sealed record LoginResponse(string AccessToken, DateTimeOffset ExpiresAt, UserResponse User);
}
