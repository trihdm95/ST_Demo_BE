namespace Commerce.Domain.Inventory;

public enum InventoryOutcome
{
    Applied,
    InvalidQuantity,
    BelowReserved,
    QuantityLimit,
    VersionLimit,
    NotFound,
    VersionConflict,
    UnavailableVariant,
    StaleAdmission,
    InsufficientAvailable,
    InsufficientReserved
}

public sealed class InventoryStock
{
    private InventoryStock() { }

    public InventoryStock(Guid variantId, int onHand, DateTimeOffset updatedAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(onHand);
        VariantId = variantId;
        OnHand = onHand;
        UpdatedAt = updatedAt.ToUniversalTime();
    }

    public Guid VariantId { get; private set; }
    public int OnHand { get; private set; }
    public int Reserved { get; private set; }
    public int Available => OnHand - Reserved;
    public long Version { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public Guid AdmissionGeneration { get; private set; }
    public bool AdmissionRebuildRequired { get; private set; } = true;

    public InventoryOutcome Adjust(int delta, DateTimeOffset now)
    {
        if (delta == 0) return InventoryOutcome.InvalidQuantity;
        var nextOnHand = (long)OnHand + delta;
        if (nextOnHand < Reserved) return InventoryOutcome.BelowReserved;
        if (nextOnHand > int.MaxValue) return InventoryOutcome.QuantityLimit;
        return Apply((int)nextOnHand, Reserved, now);
    }

    public InventoryOutcome Reserve(int quantity, DateTimeOffset now)
    {
        if (quantity <= 0) return InventoryOutcome.InvalidQuantity;
        if (quantity > Available) return InventoryOutcome.InsufficientAvailable;
        return Apply(OnHand, Reserved + quantity, now);
    }

    public InventoryOutcome Release(int quantity, DateTimeOffset now) => ReduceReserved(quantity, false, now);

    public InventoryOutcome Confirm(int quantity, DateTimeOffset now) => ReduceReserved(quantity, true, now);

    private InventoryOutcome ReduceReserved(int quantity, bool confirm, DateTimeOffset now)
    {
        if (quantity <= 0) return InventoryOutcome.InvalidQuantity;
        if (quantity > Reserved) return InventoryOutcome.InsufficientReserved;
        return Apply(confirm ? OnHand - quantity : OnHand, Reserved - quantity, now);
    }

    private InventoryOutcome Apply(int onHand, int reserved, DateTimeOffset now)
    {
        if (Version == long.MaxValue) return InventoryOutcome.VersionLimit;

        OnHand = onHand;
        Reserved = reserved;
        Version++;
        if (now > UpdatedAt) UpdatedAt = now.ToUniversalTime();
        return InventoryOutcome.Applied;
    }
}
