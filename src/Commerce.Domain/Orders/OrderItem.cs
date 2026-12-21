using Commerce.Domain.Catalog;

namespace Commerce.Domain.Orders;

public sealed record PurchaseSnapshot(Guid ProductId, Guid VariantId, string ProductName, string Description, string Sku, decimal UnitPrice);

public sealed class OrderItem
{
    public const int MaximumQuantity = 100;

    private OrderItem() { }

    public OrderItem(Guid orderId, PurchaseSnapshot snapshot, int quantity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quantity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quantity, MaximumQuantity);
        if (!CatalogRules.IsPriceValid(snapshot.UnitPrice))
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot), "The unit price is outside the catalog price bounds.");
        }

        OrderId = orderId;
        ProductId = snapshot.ProductId;
        VariantId = snapshot.VariantId;
        ProductName = snapshot.ProductName;
        Description = snapshot.Description;
        Sku = snapshot.Sku;
        UnitPrice = snapshot.UnitPrice;
        Quantity = quantity;
        Total = UnitPrice * Quantity;
    }

    public Guid OrderId { get; private set; }
    public Guid ProductId { get; private set; }
    public Guid VariantId { get; private set; }
    public string ProductName { get; private set; } = null!;
    public string Description { get; private set; } = null!;
    public string Sku { get; private set; } = null!;
    public decimal UnitPrice { get; private set; }
    public int Quantity { get; private set; }
    public string Currency { get; private set; } = "USD";
    public decimal Total { get; private set; }

    public bool Matches(Guid variantId, int quantity) => VariantId == variantId && Quantity == quantity;
}
