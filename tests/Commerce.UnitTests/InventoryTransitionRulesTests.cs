using Commerce.Domain.Inventory;

namespace Commerce.UnitTests;

public sealed class InventoryTransitionRulesTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Fact]
    public void ReserveReleaseAndConfirmHaveDistinctQuantityEffects()
    {
        var stock = new InventoryStock(Guid.NewGuid(), 10, Start);
        Assert.Equal(InventoryOutcome.Applied, stock.Reserve(4, Start.AddSeconds(1)));
        AssertState(stock, 10, 4, 6, 1);
        Assert.Equal(InventoryOutcome.Applied, stock.Release(1, Start.AddSeconds(2)));
        AssertState(stock, 10, 3, 7, 2);
        Assert.Equal(InventoryOutcome.Applied, stock.Confirm(2, Start.AddSeconds(3)));
        AssertState(stock, 8, 1, 7, 3);
        Assert.Equal(Start.AddSeconds(3), stock.UpdatedAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void AllTransitionsRejectNonpositiveQuantity(int quantity)
    {
        var stock = new InventoryStock(Guid.NewGuid(), 10, Start);
        Assert.Equal(InventoryOutcome.InvalidQuantity, stock.Reserve(quantity, Start));
        Assert.Equal(InventoryOutcome.InvalidQuantity, stock.Release(quantity, Start));
        Assert.Equal(InventoryOutcome.InvalidQuantity, stock.Confirm(quantity, Start));
        AssertState(stock, 10, 0, 10, 0);
    }

    [Fact]
    public void RejectsInsufficientAvailabilityReservedQuantityAndBelowReservedAdjustments()
    {
        var stock = new InventoryStock(Guid.NewGuid(), 8, Start);
        Assert.Equal(InventoryOutcome.Applied, stock.Reserve(5, Start));
        Assert.Equal(InventoryOutcome.InsufficientAvailable, stock.Reserve(4, Start.AddSeconds(1)));
        Assert.Equal(InventoryOutcome.InsufficientReserved, stock.Release(6, Start.AddSeconds(1)));
        Assert.Equal(InventoryOutcome.InsufficientReserved, stock.Confirm(6, Start.AddSeconds(1)));
        Assert.Equal(InventoryOutcome.BelowReserved, stock.Adjust(-4, Start.AddSeconds(1)));
        AssertState(stock, 8, 5, 3, 1);
        Assert.Equal(Start, stock.UpdatedAt);
    }

    [Fact]
    public void FullIntRangeCanBeReservedAndConfirmedWithoutOverflow()
    {
        var stock = new InventoryStock(Guid.NewGuid(), int.MaxValue, Start);
        Assert.Equal(InventoryOutcome.Applied, stock.Reserve(int.MaxValue, Start));
        Assert.Equal(InventoryOutcome.InsufficientAvailable, stock.Reserve(1, Start));
        AssertState(stock, int.MaxValue, int.MaxValue, 0, 1);
        Assert.Equal(InventoryOutcome.Applied, stock.Confirm(int.MaxValue, Start));
        AssertState(stock, 0, 0, 0, 2);
    }

    private static void AssertState(InventoryStock stock, int onHand, int reserved, int available, long version)
    {
        Assert.Equal(onHand, stock.OnHand);
        Assert.Equal(reserved, stock.Reserved);
        Assert.Equal(available, stock.Available);
        Assert.Equal(version, stock.Version);
    }
}
