using Commerce.Application.Inventory;
using Commerce.Infrastructure.Inventory;
using Commerce.Infrastructure.Orders;
using Microsoft.AspNetCore.SignalR;
using Npgsql;

namespace Commerce.Api.Realtime;

internal sealed class RealtimeUpdates(WatchLists watchers, IServiceScopeFactory scopes, IHubContext<InventoryHub> inventory,
    IHubContext<OrderHub> orders, ILogger<RealtimeUpdates> logger) : BackgroundService
{
    private readonly Dictionary<Guid, VariantAvailability[]> availability = [];
    private readonly Dictionary<Guid, long> versions = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1400));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var products = watchers.Products.Keys.Select(key => key.Id).ToHashSet();
            var orderIds = watchers.Orders.Keys.Select(key => key.Id).ToHashSet();
            foreach (var id in availability.Keys.Where(id => !products.Contains(id)).ToArray()) availability.Remove(id);
            foreach (var id in versions.Keys.Where(id => !orderIds.Contains(id)).ToArray()) versions.Remove(id);
            if (products.Count == 0 && orderIds.Count == 0) continue;

            await using var scope = scopes.CreateAsyncScope();
            var stock = scope.ServiceProvider.GetRequiredService<InventoryStore>();
            var workflow = scope.ServiceProvider.GetRequiredService<OrderWorkflow>();
            try
            {
                foreach (var id in products)
                {
                    var state = await stock.AvailabilityAsync(id, stoppingToken);
                    if (state is null || availability.TryGetValue(id, out var previous) && previous.SequenceEqual(state.Variants)) continue;
                    await inventory.Clients.Group(InventoryHub.Group(id)).SendAsync("AvailabilityChanged", state, stoppingToken);
                    availability[id] = state.Variants;
                }
                foreach (var id in orderIds)
                {
                    var state = await workflow.FindAsync(id, null, stoppingToken);
                    if (state is null || versions.TryGetValue(id, out var version) && version >= state.Version) continue;
                    await orders.Clients.Group(OrderHub.Group(id)).SendAsync("OrderChanged", state, stoppingToken);
                    versions[id] = state.Version;
                }
            }
            catch (Exception error) when (error is NpgsqlException { IsTransient: true } or
                InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } })
            {
                logger.LogDebug("Realtime updates will retry after database recovery");
            }
        }
    }
}
