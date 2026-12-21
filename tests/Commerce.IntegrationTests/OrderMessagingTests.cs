using System.Net;
using System.Text.Json;
using Commerce.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

public sealed partial class PurchaseHttpTests
{
    [Fact]
    public async Task MandatoryPublicationRetriesUnroutedMessageAndDeliveryUsesTheDurableId()
    {
        await using var setup = await CreateStock(2);
        using var buyer = await setup.Host.SignInAsync("user1");
        var order = await Read(await Buy(buyer, setup.Variant, 1, "publish"), HttpStatusCode.Created);
        await using var broker = InfrastructureFixture.CreateRabbitMq();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        await broker.StartAsync(token);
        var factory = new ConnectionFactory { Uri = new Uri(broker.GetConnectionString()) };
        await using var connection = await factory.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), token);
        await channel.ExchangeDeclareAsync(OutboxPublisher.Exchange, ExchangeType.Direct, durable: true, cancellationToken: token);

        await using var database = Open(setup);
        var original = await database.Outbox.AsNoTracking().SingleAsync(token);
        await using var scope = setup.Host.Services.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<OutboxPublisher>();
        Assert.True(await publisher.PublishNextAsync(channel, token));
        var failed = await database.Outbox.AsNoTracking().SingleAsync(token);
        Assert.Equal(original.Id, failed.Id);
        Assert.Equal(1, failed.Attempts);
        Assert.Null(failed.PublishedAt);

        await OutboxPublisher.DeclareAsync(channel, token);
        await database.Database.ExecuteSqlAsync($"UPDATE outbox_messages SET available_at = clock_timestamp()", token);
        Assert.True(await publisher.PublishNextAsync(channel, token));
        var delivery = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(OutboxPublisher.Queue, autoAck: false, token));
        Assert.Equal(original.Id.ToString("D"), delivery.BasicProperties.MessageId);
        Assert.Equal("PaymentRequested", delivery.BasicProperties.Type);
        Assert.Equal(DeliveryModes.Persistent, delivery.BasicProperties.DeliveryMode);
        Assert.NotNull((await database.Outbox.AsNoTracking().SingleAsync(token)).PublishedAt);
        var message = Assert.IsType<OrderMessage>(JsonSerializer.Deserialize<OrderMessage>(delivery.Body.Span, JsonSerializerOptions.Web));
        Assert.Equal(order.Id, message.OrderId);

        await database.Database.ExecuteSqlAsync($"UPDATE orders SET expires_at = clock_timestamp() + interval '30 minutes' WHERE id = {order.Id}", token);
        var workflow = scope.ServiceProvider.GetRequiredService<OrderWorkflow>();
        await workflow.HandleAsync(original.Id, delivery.BasicProperties.Type!, message, token);
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, token);
        await workflow.HandleAsync(original.Id, delivery.BasicProperties.Type!, message, token);
        Assert.Equal(1, await database.Outbox.CountAsync(row => row.Type == "PaymentResult", token));
    }
}
