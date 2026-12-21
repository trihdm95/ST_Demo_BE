using Commerce.Infrastructure.Orders;
using Npgsql;

internal sealed class OrderExpiration(IServiceScopeFactory scopes, ILogger<OrderExpiration> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await using var scope = scopes.CreateAsyncScope();
            var orders = scope.ServiceProvider.GetRequiredService<OrderWorkflow>();
            try
            {
                for (var processed = 0; processed < 32; processed++)
                {
                    if (await orders.ExpireDueAsync(stoppingToken) == 0) break;
                }
            }
            catch (Exception error) when (error is NpgsqlException { IsTransient: true } or
                InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } })
            {
                logger.LogWarning("Order expiration will retry after a database connection failure");
            }
        }
    }
}
