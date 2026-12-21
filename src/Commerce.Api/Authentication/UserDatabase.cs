using Commerce.Domain.Users;
using Commerce.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Authentication;

internal static class UserDatabase
{
    public static async Task InitializeAsync(CommerceDbContext database, IPasswordHasher<UserAccount> hasher,
        string environment, bool seedDemoAccounts, TimeProvider clock, CancellationToken cancellationToken = default)
    {
        await database.Database.MigrateAsync(cancellationToken);
        if (!seedDemoAccounts || (!environment.Equals(Environments.Development, StringComparison.OrdinalIgnoreCase)
            && !environment.Equals("Demo", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        string[] usernames = ["admin", "user1", "user2", "user3"];
        var existing = await database.Users.Where(user => usernames.Contains(user.Username))
            .Select(user => user.Username).ToListAsync(cancellationToken);

        foreach (var username in usernames.Except(existing))
        {
            var user = new UserAccount
            {
                Id = Guid.NewGuid(), Username = username,
                Role = username == "admin" ? UserRole.Admin : UserRole.Customer,
                IsActive = true, CreatedAt = clock.GetUtcNow()
            };
            var hash = hasher.HashPassword(user, "123456");

            await database.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO user_accounts (id, username, password_hash, role, is_active, created_at)
                VALUES ({user.Id}, {user.Username}, {hash}, {user.Role.ToString()}, {user.IsActive}, {user.CreatedAt})
                ON CONFLICT (username) DO NOTHING
                """, cancellationToken);
        }
    }
}
