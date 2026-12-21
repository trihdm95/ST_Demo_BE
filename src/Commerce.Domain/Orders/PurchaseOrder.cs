namespace Commerce.Domain.Orders;

public sealed class PurchaseOrder
{
    public const string PendingPayment = "PendingPayment";
    public const string Paid = "Paid";
    public const string Cancelled = "Cancelled";
    public const string Expired = "Expired";
    public const int MaximumKeyLength = 128;

    private PurchaseOrder() { }

    public PurchaseOrder(Guid customerId, string key, PurchaseSnapshot snapshot, int quantity, DateTimeOffset now, TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        Id = Guid.NewGuid();
        CustomerId = customerId;
        IdempotencyKey = NormalizeKey(key) ?? throw new ArgumentException("Invalid idempotency key.", nameof(key));
        Status = PendingPayment;
        CreatedAt = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);
        ExpiresAt = CreatedAt.Add(duration);
        Item = new OrderItem(Id, snapshot, quantity);
        Reservation = new InventoryReservation(Id, snapshot.VariantId);
    }

    public Guid Id { get; private set; }
    public Guid CustomerId { get; private set; }
    public string IdempotencyKey { get; private set; } = null!;
    public string Status { get; private set; } = null!;
    public long Version { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public string PaymentStatus { get; private set; } = "Pending";
    public string ShippingStatus { get; private set; } = "NotRequested";
    public string NotificationStatus { get; private set; } = "NotRequested";
    public string? ShipmentReference { get; private set; }
    public OrderItem Item { get; private set; } = null!;
    public InventoryReservation Reservation { get; private set; } = null!;

    public StockTransition ApplyPayment(bool success, DateTimeOffset now)
    {
        var expired = Expire(now);
        if (Status is Expired or Cancelled)
        {
            if (success && PaymentStatus != "ReconciliationRequired")
            {
                PaymentStatus = "ReconciliationRequired";
                Version++;
            }
            return expired;
        }
        if (Status != PendingPayment) return StockTransition.None;
        Status = success ? Paid : Cancelled;
        PaymentStatus = success ? "Succeeded" : "Failed";
        if (success) ShippingStatus = NotificationStatus = "Pending";
        Reservation.SetState(success ? "Confirmed" : "Released");
        Version++;
        return success ? StockTransition.Confirm : StockTransition.Release;
    }

    public StockTransition Expire(DateTimeOffset now)
    {
        if (Status != PendingPayment || now < ExpiresAt) return StockTransition.None;
        Release(Expired, "Expired");
        return StockTransition.Release;
    }

    public StockTransition Cancel(DateTimeOffset now)
    {
        if (Status != PendingPayment || now >= ExpiresAt) return StockTransition.None;
        Release(Cancelled, "Cancelled");
        return StockTransition.Release;
    }

    public bool CompleteShipping()
    {
        if (Status != Paid || ShippingStatus != "Pending") return false;
        ShippingStatus = "Shipped";
        ShipmentReference = $"SHIP-{Id:N}";
        Version++;
        return true;
    }

    public bool CompleteNotification()
    {
        if (Status != Paid || NotificationStatus != "Pending") return false;
        NotificationStatus = "Sent";
        Version++;
        return true;
    }

    private void Release(string status, string payment)
    {
        Status = status;
        PaymentStatus = payment;
        Reservation.SetState("Released");
        Version++;
    }

    public static string? NormalizeKey(string? key)
    {
        var value = key?.Trim(' ', '\t');
        return value is { Length: >= 1 and <= MaximumKeyLength }
            && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            ? value : null;
    }
}

public enum StockTransition { None, Confirm, Release }

public sealed class InventoryReservation
{
    public const string Active = "Active";

    private InventoryReservation() { }

    internal InventoryReservation(Guid orderId, Guid variantId)
    {
        OrderId = orderId;
        VariantId = variantId;
        State = Active;
    }

    public Guid OrderId { get; private set; }
    public Guid VariantId { get; private set; }
    public string State { get; private set; } = null!;

    internal void SetState(string state) => State = state;
}
