using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Commerce.Domain.Users;
using Commerce.Infrastructure.Inventory;
using Commerce.Infrastructure.Orders;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Commerce.Api.Realtime;

internal sealed class WatchLists
{
    public ConcurrentDictionary<(string Connection, Guid Id), byte> Products { get; } = new();
    public ConcurrentDictionary<(string Connection, Guid Id), byte> Orders { get; } = new();

    public static void Forget(ConcurrentDictionary<(string Connection, Guid Id), byte> items, string connection)
    {
        foreach (var key in items.Keys.Where(key => key.Connection == connection)) items.TryRemove(key, out _);
    }
}

internal sealed class InventoryHub(WatchLists watchers, InventoryStore stocks) : Hub
{
    public async Task WatchProduct(Guid productId)
    {
        var key = (Context.ConnectionId, productId);
        if (watchers.Products.ContainsKey(key)) return;
        if (watchers.Products.Keys.Count(item => item.Connection == key.ConnectionId) >= 12)
            throw new HubException("Too many product subscriptions.");
        if (await stocks.AvailabilityAsync(productId, Context.ConnectionAborted) is null)
            throw new HubException("Product unavailable.");
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(productId), Context.ConnectionAborted);
        watchers.Products.TryAdd(key, 0);
    }

    public async Task UnwatchProduct(Guid productId)
    {
        watchers.Products.TryRemove((Context.ConnectionId, productId), out _);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(productId));
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        WatchLists.Forget(watchers.Products, Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    internal static string Group(Guid id) => $"product:{id:D}";
}

[Authorize(Roles = nameof(UserRole.Customer))]
internal sealed class OrderHub(WatchLists watchers, OrderWorkflow orders) : Hub
{
    public async Task WatchOrder(Guid orderId)
    {
        if (!Guid.TryParse(Context.User?.FindFirstValue(JwtRegisteredClaimNames.Sub), out var owner)
            || await orders.FindAsync(orderId, owner, Context.ConnectionAborted) is null)
        {
            throw new HubException("Order unavailable.");
        }

        var key = (Context.ConnectionId, orderId);
        if (watchers.Orders.ContainsKey(key)) return;
        if (watchers.Orders.Keys.Count(item => item.Connection == key.ConnectionId) >= 12)
            throw new HubException("Too many order subscriptions.");
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(orderId), Context.ConnectionAborted);
        watchers.Orders.TryAdd(key, 0);
    }

    public async Task UnwatchOrder(Guid orderId)
    {
        watchers.Orders.TryRemove((Context.ConnectionId, orderId), out _);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(orderId));
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        WatchLists.Forget(watchers.Orders, Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    internal static string Group(Guid id) => $"order:{id:D}";
}
