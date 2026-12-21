using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Commerce.Domain.Users;
using Microsoft.IdentityModel.Tokens;

namespace Commerce.Api.Authentication;

internal sealed class JwtTokens(IConfiguration configuration, IHostEnvironment environment, TimeProvider clock)
{
    private readonly string issuer = configuration["Jwt:Issuer"] ?? "commerce-api";
    private readonly string audience = configuration["Jwt:Audience"] ?? "commerce-client";
    private readonly TimeSpan lifetime = ReadLifetime(configuration);
    private readonly SymmetricSecurityKey signingKey = ReadSigningKey(configuration, environment);

    public TokenValidationParameters ValidationParameters => new()
    {
        ValidateIssuer = true,
        ValidIssuer = issuer,
        ValidateAudience = true,
        ValidAudience = audience,
        IgnoreTrailingSlashWhenValidatingAudience = false,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = signingKey,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero,
        NameClaimType = JwtRegisteredClaimNames.UniqueName,
        RoleClaimType = "role"
    };

    public (string AccessToken, DateTimeOffset ExpiresAt) Issue(UserAccount user)
    {
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
        var expiresAt = issuedAt.Add(lifetime);
        Claim[] claims =
        [
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.UniqueName, user.Username),
            new("role", user.Role.ToString()),
            new(JwtRegisteredClaimNames.Iat, issuedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ClaimValueTypes.Integer64)
        ];
        // A small backwards wall-clock adjustment can occur between login and the first request.
        // Backdate only the issued token's activation time. The expiry check retains zero clock skew.
        var token = new JwtSecurityToken(issuer, audience, claims, issuedAt.AddSeconds(-5).UtcDateTime, expiresAt.UtcDateTime,
            new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256));

        return (new JwtSecurityTokenHandler().WriteToken(token), expiresAt);
    }

    private static TimeSpan ReadLifetime(IConfiguration configuration)
    {
        var expirationMinutes = configuration.GetValue("Jwt:ExpirationMinutes", 60);
        if (expirationMinutes <= 0)
        {
            throw new InvalidOperationException("Jwt:ExpirationMinutes must be positive.");
        }

        return TimeSpan.FromMinutes(expirationMinutes);
    }

    private static SymmetricSecurityKey ReadSigningKey(IConfiguration configuration, IHostEnvironment environment)
    {
        var configuredKey = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(configuredKey) && (environment.IsDevelopment() || environment.IsEnvironment("Demo")))
        {
            return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        }

        if (string.IsNullOrWhiteSpace(configuredKey) || Encoding.UTF8.GetByteCount(configuredKey) < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must provide at least 32 bytes.");
        }

        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuredKey));
    }
}
