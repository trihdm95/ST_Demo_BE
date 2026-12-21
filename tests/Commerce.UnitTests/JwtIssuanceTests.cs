using System.IdentityModel.Tokens.Jwt;
using Commerce.Api.Authentication;
using Commerce.Domain.Users;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Commerce.UnitTests;

public sealed class JwtIssuanceTests
{
    [Fact]
    public void IssuedTokensTolerateSmallClockRegressionWithoutExtendingExpiration()
    {
        var issuedAt = new DateTimeOffset(2031, 3, 14, 9, 26, 53, TimeSpan.Zero);
        var tokens = new JwtTokens(new ConfigurationBuilder().Build(), new DevelopmentHost(), new FixedClock(issuedAt));
        var account = new UserAccount { Id = Guid.NewGuid(), Username = "customer", Role = UserRole.Customer, CreatedAt = issuedAt };
        var (value, expiresAt) = tokens.Issue(account);
        var token = new JwtSecurityTokenHandler().ReadJwtToken(value);

        Assert.Equal(issuedAt.UtcDateTime, token.IssuedAt);
        Assert.True(token.ValidFrom <= issuedAt.AddSeconds(-4).UtcDateTime);
        Assert.Equal(issuedAt.AddMinutes(60), expiresAt);
        Assert.Equal(expiresAt.UtcDateTime, token.ValidTo);
        Assert.Equal(TimeSpan.Zero, tokens.ValidationParameters.ClockSkew);
    }

    private sealed class FixedClock(DateTimeOffset current) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => current;
    }

    private sealed class DevelopmentHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "commerce-test";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
