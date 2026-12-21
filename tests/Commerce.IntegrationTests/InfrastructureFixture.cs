using DotNet.Testcontainers.Containers;
using Docker.DotNet.Models;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

namespace Commerce.IntegrationTests;

public sealed class InfrastructureFixture : IAsyncLifetime
{
    private const string PurposeLabel = "com.st-commerce-demo.purpose";
    private const string Purpose = "integration";
    internal const string BrokerUsername = "commerce";
    internal const string BrokerPassword = "commerce-rabbit-test";

    public PostgreSqlContainer Postgres { get; } = CreatePostgres();

    internal static PostgreSqlContainer CreatePostgres() => new PostgreSqlBuilder("postgres:17-alpine")
        .WithLabel(PurposeLabel, Purpose)
        .WithCreateParameterModifier(BindToLoopback)
        .Build();

    public RedisContainer Redis { get; } = CreateRedis();

    internal static RedisContainer CreateRedis() => new RedisBuilder("redis:8-alpine")
        .WithLabel(PurposeLabel, Purpose)
        .WithCreateParameterModifier(BindToLoopback)
        .Build();

    public RabbitMqContainer RabbitMq { get; } = CreateRabbitMq();

    internal static RabbitMqContainer CreateRabbitMq() => new RabbitMqBuilder("rabbitmq:4")
        .WithUsername(BrokerUsername)
        .WithPassword(BrokerPassword)
        .WithLabel(PurposeLabel, Purpose)
        .WithCreateParameterModifier(BindToLoopback)
        .Build();

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await Task.WhenAll(Postgres.StartAsync(timeout.Token), Redis.StartAsync(timeout.Token),
            RabbitMq.StartAsync(timeout.Token));
    }

    public Task DisposeAsync()
    {
        IContainer[] containers = [Postgres, Redis, RabbitMq];
        return Task.WhenAll(containers.Select(container => container.DisposeAsync().AsTask()));
    }

    private static void BindToLoopback(CreateContainerParameters config)
    {
        var portBindings = config.HostConfig?.PortBindings
            ?? throw new InvalidOperationException("Test containers require dynamic host port bindings.");
        foreach (var binding in portBindings.Values.SelectMany(bindings => bindings))
        {
            binding.HostIP = "127.0.0.1";
        }
    }
}
