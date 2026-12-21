using System.Net;
using System.Net.Http.Json;
using Commerce.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

public sealed partial class PurchaseHttpTests
{
    [Fact]
    public async Task OrderHistoryIsOwnedAndCancellationReleasesStockExactlyOnce()
    {
        await using var setup = await CreateStock(4);
        using var buyer = await setup.Host.SignInAsync("user1");
        using var other = await setup.Host.SignInAsync("user2");
        using var admin = await setup.Host.SignInAsync();
        var purchase = await Read(await Buy(buyer, setup.Variant, 2, "cancel-order"), HttpStatusCode.Created);
        await using var database = Open(setup);
        await database.Database.ExecuteSqlAsync($"UPDATE orders SET expires_at = clock_timestamp() + interval '30 minutes' WHERE id = {purchase.Id}");
        Assert.Equal(purchase.Id, (await Read(await buyer.GetAsync($"/api/v1/orders/{purchase.Id}"))).Id);
        await Problem(await other.GetAsync($"/api/v1/orders/{purchase.Id}"), HttpStatusCode.NotFound, "not_found");
        await Problem(await other.PostAsync($"/api/v1/orders/{purchase.Id}/cancel", null), HttpStatusCode.NotFound, "not_found");
        Assert.Equal(1, (await Read(await buyer.GetAsync("/api/v1/orders"))).Body.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await Read(await other.GetAsync("/api/v1/orders"))).Body.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, (await Read(await admin.GetAsync("/api/v1/admin/orders"))).Body.GetProperty("totalCount").GetInt32());
        for (var retry = 0; retry < 2; retry++)
        {
            var cancelled = await Read(await buyer.PostAsync($"/api/v1/orders/{purchase.Id}/cancel", null));
            Assert.Equal("Cancelled", cancelled.Body.GetProperty("status").GetString());
            Assert.Equal("Released", cancelled.Body.GetProperty("reservationState").GetString());
        }
        Assert.Equal(0, (await Counts(database, setup.Variant)).Reserved);
        Assert.Equal(4, (await Counts(database, setup.Variant)).OnHand);
    }

    [Theory]
    [InlineData("Success", "Paid", 3, "Confirmed")]
    [InlineData("Failure", "Cancelled", 4, "Released")]
    [InlineData("Pending", "Expired", 4, "Released")]
    public async Task PaymentsAndExpirationUpdateStockOnlyOnce(string mode, string status, int onHand, string reservationState)
    {
        await using var setup = await CreateStock(4);
        using var buyer = await setup.Host.SignInAsync("user1");
        var order = await Read(await Buy(buyer, setup.Variant, 1, mode), HttpStatusCode.Created);
        await using var database = Open(setup);
        await database.Database.ExecuteSqlAsync($"UPDATE orders SET expires_at = clock_timestamp() + interval '30 minutes' WHERE id = {order.Id}");
        await using var scope = setup.Host.Services.CreateAsyncScope();
        var workflow = scope.ServiceProvider.GetRequiredService<OrderWorkflow>();
        var messageId = Guid.NewGuid();
        if (mode == "Pending")
        {
            await database.Database.ExecuteSqlAsync($"UPDATE orders SET expires_at = clock_timestamp() WHERE id = {order.Id}");
            Assert.Equal(1, await workflow.ExpireDueAsync(CancellationToken.None));
            Assert.Equal(0, await workflow.ExpireDueAsync(CancellationToken.None));
            await workflow.HandleAsync(messageId, "PaymentResult", new(order.Id, true), CancellationToken.None);
        }
        else
        {
            await workflow.HandleAsync(messageId, "PaymentResult", new(order.Id, mode == "Success"), CancellationToken.None);
            await workflow.HandleAsync(messageId, "PaymentResult", new(order.Id, mode == "Success"), CancellationToken.None);
        }

        var current = await Read(await buyer.GetAsync($"/api/v1/orders/{order.Id}"));
        Assert.Equal(status, current.Body.GetProperty("status").GetString());
        Assert.Equal(reservationState, current.Body.GetProperty("reservationState").GetString());
        if (mode == "Pending") Assert.Equal("ReconciliationRequired", current.Body.GetProperty("paymentStatus").GetString());
        var stock = await Counts(database, setup.Variant);
        Assert.Equal(onHand, stock.OnHand);
        Assert.Equal(0, stock.Reserved);
        var sideEffects = await database.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM outbox_messages WHERE type IN ('ShippingRequested','ConfirmationRequested')").SingleAsync();
        Assert.Equal(mode == "Success" ? 2 : 0, sideEffects);
        foreach (var effect in new[] { "ShippingRequested", "ConfirmationRequested" })
        {
            var effectId = Guid.NewGuid();
            await workflow.HandleAsync(effectId, effect, new(order.Id), CancellationToken.None);
            await workflow.HandleAsync(effectId, effect, new(order.Id), CancellationToken.None);
            await workflow.HandleAsync(Guid.NewGuid(), effect, new(order.Id), CancellationToken.None);
        }
        var fulfilled = (await Read(await buyer.GetAsync($"/api/v1/orders/{order.Id}"))).Body;
        Assert.Equal(mode == "Success" ? "Shipped" : "NotRequested", fulfilled.GetProperty("shippingStatus").GetString());
        Assert.Equal(mode == "Success" ? "Sent" : "NotRequested", fulfilled.GetProperty("notificationStatus").GetString());
        Assert.Equal(current.Body.GetProperty("version").GetInt64() + (mode == "Success" ? 2 : 0), fulfilled.GetProperty("version").GetInt64());
    }

    [Fact]
    public async Task PaymentAndCancellationRaceLeavesExactlyOneTerminalStockTransition()
    {
        await using var setup = await CreateStock(2);
        using var buyer = await setup.Host.SignInAsync("user1");
        var order = await Read(await Buy(buyer, setup.Variant, 1, "race"), HttpStatusCode.Created);
        await using var database = Open(setup);
        await database.Database.ExecuteSqlAsync($"UPDATE orders SET expires_at = clock_timestamp() + interval '30 minutes' WHERE id = {order.Id}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var scope = setup.Host.Services.CreateAsyncScope();
        var payment = scope.ServiceProvider.GetRequiredService<OrderWorkflow>()
            .HandleAsync(Guid.NewGuid(), "PaymentResult", new(order.Id, true), timeout.Token);
        using var cancellation = await buyer.PostAsync($"/api/v1/orders/{order.Id}/cancel", null, timeout.Token);
        await payment;
        var result = (await Read(await buyer.GetAsync($"/api/v1/orders/{order.Id}", timeout.Token))).Body;
        var counts = await Counts(database, setup.Variant);
        Assert.Equal(0, counts.Reserved);
        if (result.GetProperty("status").GetString() == "Paid")
        {
            Assert.Equal(HttpStatusCode.Conflict, cancellation.StatusCode);
            Assert.Equal(1, counts.OnHand);
        }
        else
        {
            Assert.Equal("Cancelled", result.GetProperty("status").GetString());
            Assert.Equal("ReconciliationRequired", result.GetProperty("paymentStatus").GetString());
            Assert.Equal(HttpStatusCode.OK, cancellation.StatusCode);
            Assert.Equal(2, counts.OnHand);
        }
    }
}
