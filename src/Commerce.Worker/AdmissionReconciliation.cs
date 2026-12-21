using Commerce.Infrastructure.Orders;
using Npgsql;
using StackExchange.Redis;

internal sealed class AdmissionReconciliation(IServiceScopeFactory scopes, ILogger<AdmissionReconciliation> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Guid? cursor = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                cursor = await scope.ServiceProvider.GetRequiredService<AdmissionRecovery>().SweepAsync(cursor, stoppingToken);
            }
            catch (Exception error) when (error is NpgsqlException { IsTransient: true }
                or InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } }
                or RedisConnectionException or RedisTimeoutException)
            {
                logger.LogDebug("Admission reconciliation temporarily unavailable ({ErrorType})", error.GetType().Name);
            }
        }
    }
}
