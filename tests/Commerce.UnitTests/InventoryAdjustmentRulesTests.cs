using Commerce.Domain.Inventory;

namespace Commerce.UnitTests;

public sealed class InventoryAdjustmentRulesTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public void InitializesAvailableOnlyStock(int onHand)
    {
        var variantId = Guid.NewGuid();
        var stock = new InventoryStock(variantId, onHand, Start);

        Assert.Equal(variantId, stock.VariantId);
        Assert.Equal(onHand, stock.Available);
        Assert.Equal(0, stock.Reserved);
        Assert.Equal(0, stock.Version);
    }

    [Fact]
    public void RejectsNegativeInitialStock() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new InventoryStock(Guid.NewGuid(), -1, Start));

    [Fact]
    public void SignedAdjustmentsAdvanceVersionAndTime()
    {
        var stock = new InventoryStock(Guid.NewGuid(), 3, Start);
        Assert.Equal(InventoryOutcome.Applied, stock.Adjust(5, Start.AddSeconds(1)));
        Assert.Equal(8, stock.OnHand);
        Assert.Equal(1, stock.Version);
        Assert.Equal(Start.AddSeconds(1), stock.UpdatedAt);
        Assert.Equal(InventoryOutcome.Applied, stock.Adjust(-8, Start.AddSeconds(2)));
        Assert.Equal(0, stock.Available);
        Assert.Equal(2, stock.Version);
    }

    [Theory]
    [InlineData(1, 0, InventoryOutcome.InvalidQuantity)]
    [InlineData(5, -6, InventoryOutcome.BelowReserved)]
    [InlineData(5, int.MinValue, InventoryOutcome.BelowReserved)]
    [InlineData(int.MaxValue, 1, InventoryOutcome.QuantityLimit)]
    public void RejectedAdjustmentDoesNotMutateStock(int initial, int delta, InventoryOutcome expected)
    {
        var stock = new InventoryStock(Guid.NewGuid(), initial, Start);
        Assert.Equal(expected, stock.Adjust(delta, Start.AddSeconds(1)));
        Assert.Equal(initial, stock.OnHand);
        Assert.Equal(0, stock.Version);
        Assert.Equal(Start, stock.UpdatedAt);
    }
}
