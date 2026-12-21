using Commerce.Domain.Inventory;

namespace Commerce.Application.Inventory;

public sealed record InventoryView(Guid VariantId, int OnHand, int Reserved, long Version, DateTimeOffset UpdatedAt,
    string? Sku = null, string? ProductName = null)
{
    public int Available => OnHand - Reserved;
}

public sealed record InventoryPage(InventoryView[] Items, int Page, int PageSize, int TotalCount);

public sealed record VariantAvailability(Guid VariantId, int Available, long StockVersion);

public sealed record ProductAvailability(Guid ProductId, VariantAvailability[] Variants);

public readonly record struct InventoryChange(InventoryOutcome Outcome, InventoryView? Stock = null);
