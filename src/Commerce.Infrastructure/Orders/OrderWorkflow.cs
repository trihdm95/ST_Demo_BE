using System.Data;
using Commerce.Application.Catalog;
using Commerce.Application.Orders;
using Commerce.Domain.Inventory;
using Commerce.Domain.Orders;
using Commerce.Infrastructure.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Commerce.Infrastructure.Orders;

public sealed record OrderMessage(Guid OrderId, bool? Success = null);

public sealed class OrderWorkflow(CommerceDbContext database, InventoryStore inventory, IConfiguration configuration,
    ILogger<OrderWorkflow> logger)
{
    public async Task<OrderView?> FindAsync(Guid orderId, Guid? customerId, CancellationToken cancellationToken)
    {
        var order = await WithDetails(Filter(customerId).AsNoTracking())
            .SingleOrDefaultAsync(row => row.Id == orderId, cancellationToken);
        return order is null ? null : ToView(order);
    }

    public async Task<OrderPage> ListAsync(Guid? customerId, string? status, CatalogPage page, CancellationToken cancellationToken)
    {
        var query = Filter(customerId).AsNoTracking();
        if (status is not null) query = query.Where(row => row.Status == status);
        var count = await query.CountAsync(cancellationToken);
        var orders = await WithDetails(query.OrderByDescending(row => row.CreatedAt).ThenBy(row => row.Id)
            .Skip(page.Offset).Take(page.Size)).ToArrayAsync(cancellationToken);
        return new OrderPage(orders.Select(ToView).ToArray(), page.Number, page.Size, count);
    }

    public async Task<OrderView?> CancelAsync(Guid orderId, Guid owner, CancellationToken cancellationToken)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var order = await LoadLockedAsync(orderId, owner, cancellationToken);
        if (order is null) return null;
        var now = await UtcNowAsync(cancellationToken);
        var stock = order.Cancel(now);
        await ApplyStockAsync(order, stock, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToView(order);
    }

    public async Task HandleAsync(Guid messageId, string type, OrderMessage message, CancellationToken cancellationToken)
    {
        if (messageId == Guid.Empty || message.OrderId == Guid.Empty || type is not
            ("PaymentRequested" or "PaymentResult" or "ShippingRequested" or "ConfirmationRequested") ||
            type == "PaymentResult" && message.Success is null)
        {
            throw new InvalidDataException("Invalid order message.");
        }

        database.ChangeTracker.Clear();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var inserted = await database.Database.ExecuteSqlAsync($"""
            INSERT INTO processed_messages (consumer, message_id, processed_at)
            VALUES ('orders', {messageId}, clock_timestamp()) ON CONFLICT DO NOTHING
            """, cancellationToken);
        if (inserted == 0) return;

        var order = await LoadLockedAsync(message.OrderId, null, cancellationToken)
            ?? throw new InvalidDataException("The message refers to an unknown order.");
        var now = await UtcNowAsync(cancellationToken);
        switch (type)
        {
            case "PaymentRequested" when order.Status == PurchaseOrder.PendingPayment:
                await QueueSimulatedPaymentAsync(order, now, cancellationToken);
                break;
            case "PaymentResult":
                var stock = order.ApplyPayment(message.Success!.Value, now);
                await ApplyStockAsync(order, stock, cancellationToken);
                if (stock == StockTransition.Confirm)
                {
                    database.Outbox.AddRange(
                        OutboxMessage.Create("ShippingRequested", new(order.Id), now),
                        OutboxMessage.Create("ConfirmationRequested", new(order.Id), now));
                }
                break;
            case "ShippingRequested":
                order.CompleteShipping();
                break;
            case "ConfirmationRequested":
                order.CompleteNotification();
                break;
        }

        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Processed {MessageType} {MessageId} for order {OrderId}", type, messageId, order.Id);
    }

    public async Task<int> ExpireDueAsync(CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var candidate = await database.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM orders
            WHERE status = 'PendingPayment' AND expires_at <= statement_timestamp()
            ORDER BY expires_at, id LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        if (candidate.Count == 0) return 0;
        var order = await WithDetails(database.Orders).SingleAsync(row => row.Id == candidate[0], cancellationToken);
        var transition = order.Expire(await UtcNowAsync(cancellationToken));
        await ApplyStockAsync(order, transition, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return transition == StockTransition.Release ? 1 : 0;
    }

    private async Task QueueSimulatedPaymentAsync(PurchaseOrder order, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (now >= order.ExpiresAt)
        {
            await ApplyStockAsync(order, order.Expire(now), cancellationToken);
            return;
        }

        // A second logical request cannot schedule another simulated result.
        var first = await database.Database.ExecuteSqlAsync($"""
            INSERT INTO processed_messages (consumer, message_id, processed_at)
            VALUES ('payment-request', {order.Id}, {now}) ON CONFLICT DO NOTHING
            """, cancellationToken);
        if (first == 0) return;

        var mode = (configuration["Simulators:PaymentMode"] ?? "Success").ToLowerInvariant();
        bool? result = mode switch
        {
            "success" => true,
            "failure" => false,
            "timeout" or "pending" => null,
            "random" => Random.Shared.Next(10) switch { < 7 => true, < 9 => false, _ => null },
            _ => throw new InvalidOperationException("Unsupported simulator payment mode.")
        };
        if (result is not null)
        {
            var delay = Math.Clamp(configuration.GetValue("Simulators:PaymentDelaySeconds", 5), 0, 3600);
            database.Outbox.Add(OutboxMessage.Create("PaymentResult", new(order.Id, result), now, now.AddSeconds(delay)));
        }
    }

    private IQueryable<PurchaseOrder> Filter(Guid? customerId) => customerId is { } owner
        ? database.Orders.Where(row => row.CustomerId == owner) : database.Orders;

    private static IQueryable<PurchaseOrder> WithDetails(IQueryable<PurchaseOrder> orders) =>
        orders.Include(row => row.Item).Include(row => row.Reservation);

    private async Task<PurchaseOrder?> LoadLockedAsync(Guid orderId, Guid? customerId, CancellationToken cancellationToken)
    {
        var locked = customerId is { } owner
            ? database.Orders.FromSql($"SELECT * FROM orders WHERE id = {orderId} AND customer_id = {owner} FOR UPDATE")
            : database.Orders.FromSql($"SELECT * FROM orders WHERE id = {orderId} FOR UPDATE");
        return await WithDetails(locked).SingleOrDefaultAsync(cancellationToken);
    }

    private Task<DateTimeOffset> UtcNowAsync(CancellationToken cancellationToken) =>
        database.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);

    private async Task ApplyStockAsync(PurchaseOrder order, StockTransition transition, CancellationToken cancellationToken)
    {
        if (transition == StockTransition.None) return;
        var change = transition == StockTransition.Confirm
            ? await inventory.ConfirmAsync(order.Item.VariantId, order.Item.Quantity, cancellationToken)
            : await inventory.ReleaseAsync(order.Item.VariantId, order.Item.Quantity, cancellationToken);
        if (change.Outcome != InventoryOutcome.Applied)
        {
            throw new InvalidOperationException($"Order reservation disagrees with inventory: {change.Outcome}.");
        }
    }

    public static OrderView ToView(PurchaseOrder order) => new(order.Id, order.Status, order.Version, order.CreatedAt, order.ExpiresAt,
        new OrderItemView(order.Item.ProductId, order.Item.VariantId, order.Item.ProductName, order.Item.Description,
            order.Item.Sku, order.Item.Quantity, order.Item.UnitPrice, order.Item.Currency), order.Item.Total, order.Reservation.State,
        order.CustomerId, order.PaymentStatus, order.ShippingStatus, order.NotificationStatus, order.ShipmentReference);
}
