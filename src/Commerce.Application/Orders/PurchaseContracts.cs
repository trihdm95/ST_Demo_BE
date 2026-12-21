namespace Commerce.Application.Orders;

public sealed record PurchaseRequest(Guid VariantId, int Quantity);

public enum PurchaseOutcome { Created, Replay, Conflict, NotFound, SoldOut, TemporarilyUnavailable }

public sealed record PurchaseResult(PurchaseOutcome Outcome, OrderView? Order = null);

public sealed record OrderView(Guid Id, string Status, long Version, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    OrderItemView Item, decimal Total, string ReservationState, Guid CustomerId, string PaymentStatus,
    string ShippingStatus, string NotificationStatus, string? ShipmentReference);

public sealed record OrderPage(OrderView[] Items, int Page, int PageSize, int TotalCount);

public sealed record OrderItemView(Guid ProductId, Guid VariantId, string ProductName, string Description, string Sku,
    int Quantity, decimal UnitPrice, string Currency);
