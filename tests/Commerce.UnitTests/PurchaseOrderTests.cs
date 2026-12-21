using Commerce.Domain.Orders;

namespace Commerce.UnitTests;

public sealed class PurchaseOrderTests
{
    private static readonly PurchaseSnapshot Snapshot = new(Guid.NewGuid(), Guid.NewGuid(),
        "Linen shirt", "Natural linen", "LINEN-S", 39.90m);
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 18, 15, 0, TimeSpan.FromHours(7));

    [Fact]
    public void NewOrderUsesTheSnapshotAndStartsAReservationWithAUtcDeadline()
    {
        var customer = Guid.NewGuid();
        var order = new PurchaseOrder(customer, "checkout-1", Snapshot, 3, Now, TimeSpan.FromMinutes(30));

        Assert.NotEqual(Guid.Empty, order.Id);
        Assert.Equal(customer, order.CustomerId);
        Assert.Equal("PendingPayment", order.Status);
        Assert.Equal(0, order.Version);
        Assert.Equal("Active", order.Reservation.State);
        Assert.Equal(order.Id, order.Reservation.OrderId);
        Assert.Equal(Snapshot.VariantId, order.Reservation.VariantId);
        Assert.Equal(Now.ToUniversalTime(), order.CreatedAt);
        Assert.Equal(TimeSpan.Zero, order.CreatedAt.Offset);
        Assert.Equal(Now.AddMinutes(30), order.ExpiresAt);
        Assert.Equal(Snapshot.ProductName, order.Item.ProductName);
        Assert.Equal(Snapshot.Description, order.Item.Description);
        Assert.Equal(Snapshot.Sku, order.Item.Sku);
        Assert.Equal(119.70m, order.Item.Total);
        Assert.True(order.Item.Matches(Snapshot.VariantId, 3));
        Assert.False(order.Item.Matches(Snapshot.VariantId, 2));
        Assert.False(order.Item.Matches(Guid.NewGuid(), 3));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    [InlineData(int.MaxValue)]
    public void RejectsQuantitiesOutsideTheBound(int quantity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new OrderItem(Guid.NewGuid(), Snapshot, quantity));

    [Fact]
    public void MaximumQuantityAndUnitPriceFitTheMonetaryBound()
    {
        var largest = new OrderItem(Guid.NewGuid(), Snapshot with { UnitPrice = 9_999_999_999.99m }, 100);
        Assert.Equal(999_999_999_999.00m, largest.Total);
        foreach (var invalid in new[] { 0m, 1.001m, 10_000_000_000.00m, decimal.MaxValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new OrderItem(Guid.NewGuid(), Snapshot with { UnitPrice = invalid }, 1));
        }
    }

    [Theory]
    [InlineData(" Check-out_1.2 ", "Check-out_1.2")]
    [InlineData("x", "x")]
    [InlineData("", null)]
    [InlineData("a,b", null)]
    [InlineData("a b", null)]
    [InlineData("mã", null)]
    public void NormalizesBoundedOpaqueKeys(string value, string? expected)
    {
        Assert.Equal(expected, PurchaseOrder.NormalizeKey(value));
        Assert.Null(PurchaseOrder.NormalizeKey(new string('a', 129)));
    }
}
