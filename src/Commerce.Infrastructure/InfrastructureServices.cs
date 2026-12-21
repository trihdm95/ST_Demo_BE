using Commerce.Infrastructure.Orders;
using Commerce.Infrastructure.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace Commerce.Infrastructure;

public static class InfrastructureServices
{
    public static IServiceCollection AddCommerceInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(configuration.GetConnectionString("Commerce"))
        {
            Name = "commerce"
        }.Build());
        services.AddDbContext<CommerceDbContext>((provider, options) =>
            options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>()));

        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var options = ConfigurationOptions.Parse(
                configuration["Redis:ConnectionString"] ?? throw new InvalidOperationException("Redis is not configured."));
            options.AbortOnConnectFail = false;
            options.ConnectRetry = 0;
            options.ConnectTimeout = 2_000;
            options.AsyncTimeout = 2_000;
            options.BacklogPolicy = BacklogPolicy.FailFast;
            return ConnectionMultiplexer.Connect(options);
        });

        services.AddSingleton<PurchaseSettings>();
        services.AddSingleton<RedisAdmission>();
        services.AddScoped<AdmissionRecovery>();
        services.AddScoped<InventoryStore>();
        services.AddScoped<OrderWorkflow>();
        services.AddScoped<OutboxPublisher>();

        services.AddSingleton(_ => new ConnectionFactory
        {
            HostName = configuration["RabbitMq:Host"] ?? throw new InvalidOperationException("RabbitMQ is not configured."),
            Port = configuration.GetValue("RabbitMq:Port", 5672),
            UserName = configuration["RabbitMq:Username"] ?? "guest",
            Password = configuration["RabbitMq:Password"] ?? "guest",
            RequestedConnectionTimeout = TimeSpan.FromSeconds(2)
        });

        return services;
    }
}
