using StackExchange.Redis;

namespace Commerce.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class PurchaseCollection : ICollectionFixture<PurchaseFixture>
{
    public const string Name = "Purchase PostgreSQL and Redis";
}

public sealed class PurchaseFixture : IAsyncLifetime
{
    public AuthDatabaseFixture Postgres { get; } = new();
    private readonly Testcontainers.Redis.RedisContainer redis = InfrastructureFixture.CreateRedis();
    public string RedisConnection => redis.GetConnectionString();

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await Task.WhenAll(Postgres.InitializeAsync(), redis.StartAsync(timeout.Token));
    }

    public Task DisposeAsync() => Task.WhenAll(Postgres.DisposeAsync(), redis.DisposeAsync().AsTask());

    public Task<ConnectionMultiplexer> ConnectRedisAsync(bool admin = false)
    {
        var options = ConfigurationOptions.Parse(RedisConnection);
        options.AllowAdmin = admin;
        return ConnectionMultiplexer.ConnectAsync(options);
    }
}
