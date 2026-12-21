using Commerce.Api.Authentication;
using Commerce.Domain.Users;
using Microsoft.AspNetCore.Identity;

namespace Commerce.UnitTests;

public sealed class PasswordAuthenticationTests
{
    [Theory]
    [InlineData(true, "correct-test-password", true)]
    [InlineData(true, "wrong-test-password", false)]
    [InlineData(false, "correct-test-password", false)]
    public void VerifiesTheHashAndRequiresAnActiveAccount(bool active, string password, bool expected)
    {
        var hasher = new PasswordHasher<UserAccount>();
        var user = new UserAccount { Username = "test", IsActive = active };
        user.PasswordHash = hasher.HashPassword(user, "correct-test-password");

        Assert.Equal(expected, new PasswordAuthentication(hasher).Verify(user, password));
    }

    [Fact]
    public void RejectsUnknownAccount()
    {
        var authentication = new PasswordAuthentication(new PasswordHasher<UserAccount>());
        Assert.False(authentication.Verify(null, "correct-test-password"));
    }
}
