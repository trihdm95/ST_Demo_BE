using System.Diagnostics.CodeAnalysis;
using Commerce.Domain.Users;
using Microsoft.AspNetCore.Identity;

namespace Commerce.Api.Authentication;

internal sealed class PasswordAuthentication(IPasswordHasher<UserAccount> hasher)
{
    private static readonly UserAccount DummyAccount = new() { Username = string.Empty };
    private readonly string dummyHash = hasher.HashPassword(DummyAccount, Guid.NewGuid().ToString("N"));

    public bool Verify([NotNullWhen(true)] UserAccount? user, string password)
    {
        // Verify a hash even when the username is unknown to reduce timing differences.
        var result = hasher.VerifyHashedPassword(user ?? DummyAccount, user?.PasswordHash ?? dummyHash, password);
        return user is { IsActive: true } && result != PasswordVerificationResult.Failed;
    }
}
