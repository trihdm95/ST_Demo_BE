using Commerce.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Commerce.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class AuthDatabaseCollection : ICollectionFixture<AuthDatabaseFixture>
{
    public const string Name = "Authentication PostgreSQL";
}

public sealed class AuthDatabaseFixture : IAsyncLifetime
{
    private readonly Testcontainers.PostgreSql.PostgreSqlContainer postgres = InfrastructureFixture.CreatePostgres();

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await postgres.StartAsync(timeout.Token);
    }

    public Task DisposeAsync() => postgres.DisposeAsync().AsTask();

    public async Task<CommerceDbContext> CreateDatabaseAsync()
    {
        var name = $"auth_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await command.ExecuteNonQueryAsync();

        // Each test database needs its connections closed at disposal, without retaining a pool for the rest of the suite.
        var settings = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Database = name, Pooling = false };
        return new CommerceDbContext(new DbContextOptionsBuilder<CommerceDbContext>()
            .UseNpgsql(settings.ConnectionString).Options);
    }
}
