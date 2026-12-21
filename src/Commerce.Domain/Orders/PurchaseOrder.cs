namespace Commerce.Domain.Orders;

public sealed class PurchaseOrder
{
    public const string PendingPayment = "PendingPayment";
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
    public OrderItem Item { get; private set; } = null!;
    public InventoryReservation Reservation { get; private set; } = null!;

    public static string? NormalizeKey(string? key)
    {
        var value = key?.Trim(' ', '\t');
        return value is { Length: >= 1 and <= MaximumKeyLength }
            && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            ? value : null;
    }
}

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
}
