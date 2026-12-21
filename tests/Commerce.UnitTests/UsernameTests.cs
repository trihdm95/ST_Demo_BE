using Commerce.Domain.Users;

namespace Commerce.UnitTests;

public sealed class UsernameTests
{
    [Theory]
    [InlineData(" admin ", "admin")]
    [InlineData("  ADMin\t", "admin")]
    [InlineData("User.1_ABC-2", "user.1_abc-2")]
    public void NormalizesCanonicalUsernames(string input, string expected) =>
        Assert.Equal(expected, UserAccount.NormalizeUsername(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("user 1")]
    [InlineData("user/1")]
    [InlineData("usér1")]
    [InlineData("Key")]
    public void RejectsInvalidUsernames(string? input) => Assert.Null(UserAccount.NormalizeUsername(input));

    [Fact]
    public void LimitsCanonicalUsernameTo64Characters()
    {
        Assert.Equal(new string('a', 64), UserAccount.NormalizeUsername(new string('a', 64)));
        Assert.Null(UserAccount.NormalizeUsername(new string('a', 65)));
    }
}
