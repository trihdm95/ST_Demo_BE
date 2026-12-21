using Commerce.Api.Authentication;
using Commerce.Domain.Users;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class UserDatabaseTests(AuthDatabaseFixture fixture)
{
    private static readonly PasswordHasher<UserAccount> Hasher = new();

    [Fact]
    public async Task AppliesInitialMigrationAndEnforcesUsernameUniqueness()
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await Initialize(database, "Production", false);
        var applied = (await database.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.EndsWith("_InitialUsers", applied[0]);
        Assert.Equal(database.Database.GetMigrations(), applied);

        database.Users.Add(NewAccount("same-user"));
        await database.SaveChangesAsync();
        database.Users.Add(NewAccount("same-user"));

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Demo")]
    public async Task SeedsFourHashedAccountsAndPreservesExistingPassword(string environment)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await Initialize(database, environment, true);

        var accounts = await database.Users.OrderBy(user => user.Username).ToListAsync();
        Assert.Equal(new[] { "admin", "user1", "user2", "user3" }, accounts.Select(user => user.Username));
        Assert.Equal(UserRole.Admin, accounts[0].Role);
        Assert.All(accounts.Skip(1), user => Assert.Equal(UserRole.Customer, user.Role));
        Assert.All(accounts, user =>
        {
            Assert.True(user.IsActive);
            Assert.NotEqual("123456", user.PasswordHash);
            Assert.Equal(PasswordVerificationResult.Success, Hasher.VerifyHashedPassword(user, user.PasswordHash, "123456"));
        });

        var admin = accounts[0];
        admin.PasswordHash = Hasher.HashPassword(admin, "test-replacement");
        var changedHash = admin.PasswordHash;
        admin.IsActive = false;
        await database.SaveChangesAsync();
        await Initialize(database, environment, true);
        database.ChangeTracker.Clear();

        Assert.Equal(4, await database.Users.CountAsync());
        var persisted = await database.Users.SingleAsync(user => user.Username == "admin");
        Assert.Equal(changedHash, persisted.PasswordHash);
        Assert.False(persisted.IsActive);
    }

    [Theory]
    [InlineData("Development", false)]
    [InlineData("Demo", false)]
    [InlineData("Production", true)]
    [InlineData("Staging", true)]
    public async Task RequiresBothAnApprovedEnvironmentAndExplicitSeeding(string environment, bool enabled)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await Initialize(database, environment, enabled);
        Assert.Empty(await database.Users.ToListAsync());
    }

    private static Task Initialize(CommerceDbContext database, string environment, bool enabled) =>
        UserDatabase.InitializeAsync(database, Hasher, environment, enabled, TimeProvider.System);

    private static UserAccount NewAccount(string username)
    {
        var user = new UserAccount
        {
            Id = Guid.NewGuid(), Username = username, Role = UserRole.Customer,
            IsActive = true, CreatedAt = DateTimeOffset.UtcNow
        };
        user.PasswordHash = Hasher.HashPassword(user, "test-password");
        return user;
    }
}
