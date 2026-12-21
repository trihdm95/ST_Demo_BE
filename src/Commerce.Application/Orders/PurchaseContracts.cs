namespace Commerce.Application.Orders;

public sealed record PurchaseRequest(Guid VariantId, int Quantity);

public enum PurchaseOutcome { Created, Replay, Conflict, NotFound, SoldOut, TemporarilyUnavailable }

public sealed record PurchaseResult(PurchaseOutcome Outcome, OrderView? Order = null);

public sealed record OrderView(Guid Id, string Status, long Version, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    OrderItemView Item, decimal Total, string ReservationState);

public sealed record OrderItemView(Guid ProductId, Guid VariantId, string ProductName, string Description, string Sku,
    int Quantity, decimal UnitPrice, string Currency);
