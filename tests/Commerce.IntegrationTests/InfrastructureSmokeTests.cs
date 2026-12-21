using Npgsql;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace Commerce.IntegrationTests;

[Collection(InfrastructureCollection.Name)]
public sealed class InfrastructureSmokeTests(InfrastructureFixture infrastructure)
{
    [Fact]
    public async Task PostgreSqlExecutesQueryOverItsMappedPort()
    {
        await using var connection = new NpgsqlConnection(infrastructure.Postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT 1", connection);

        Assert.Equal(1, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task RedisRoundTripsAValueOverItsMappedPort()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(infrastructure.Redis.GetConnectionString());
        var database = connection.GetDatabase();

        await database.StringSetAsync("infrastructure:smoke", "ready", TimeSpan.FromMinutes(1));

        Assert.Equal("ready", (string?)await database.StringGetAsync("infrastructure:smoke"));
    }

    [Fact]
    public async Task RabbitMqOpensChannelOverItsMappedPort()
    {
        var factory = new ConnectionFactory { Uri = new Uri(infrastructure.RabbitMq.GetConnectionString()) };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        Assert.True(channel.IsOpen);
    }
}
