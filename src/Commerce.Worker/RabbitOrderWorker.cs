using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Commerce.Infrastructure.Orders;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

internal sealed class RabbitOrderWorker(ConnectionFactory factory, IServiceScopeFactory scopes,
    IConfiguration configuration, ILogger<RabbitOrderWorker> logger) : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new("Commerce.OrderMessaging");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        factory.AutomaticRecoveryEnabled = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunConnectionAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogWarning("Order messaging will reconnect after {ErrorType}", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private async Task RunConnectionAsync(CancellationToken token)
    {
        await using var connection = await factory.CreateConnectionAsync(token);
        await using var publisher = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), token);
        await using var receiver = await connection.CreateChannelAsync(cancellationToken: token);
        await OutboxPublisher.DeclareAsync(publisher, token, Math.Clamp(configuration.GetValue("RabbitMq:MaxAttempts", 5), 1, 20));
        var prefetch = (ushort)Math.Clamp(configuration.GetValue("RabbitMq:PrefetchCount", 8), 1, 32);
        await receiver.BasicQosAsync(0, prefetch, global: false, token);
        var consumer = new AsyncEventingBasicConsumer(receiver);
        consumer.ReceivedAsync += (_, delivery) => ReceiveAsync(receiver, delivery, token);
        await receiver.BasicConsumeAsync(OutboxPublisher.Queue, autoAck: false, consumer, token);

        while (publisher.IsOpen && receiver.IsOpen)
        {
            await using var scope = scopes.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<OutboxPublisher>();
            for (var sent = 0; sent < 16; sent++)
            {
                if (!await outbox.PublishNextAsync(publisher, token)) break;
            }
            await Task.Delay(250, token);
        }
    }

    private async Task ReceiveAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken token)
    {
        var properties = delivery.BasicProperties;
        var headers = properties.Headers;
        ActivityContext.TryParse(ReadHeader(headers, "traceparent"), ReadHeader(headers, "tracestate"),
            isRemote: true, out var parent);
        using var activity = ActivitySource.StartActivity("orders.consume", ActivityKind.Consumer, parent);
        try
        {
            if (!Guid.TryParse(properties.MessageId, out var messageId) || string.IsNullOrWhiteSpace(properties.Type))
            {
                throw new InvalidDataException("Missing order message metadata.");
            }
            var message = JsonSerializer.Deserialize<OrderMessage>(delivery.Body.Span, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Missing order message payload.");
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OrderWorkflow>().HandleAsync(messageId, properties.Type, message, token);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, token);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            logger.LogWarning("Rejected invalid order delivery ({ErrorType})", error.GetType().Name);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The broker requeues unacknowledged messages when the channel closes.
        }
        catch (Exception error)
        {
            logger.LogWarning("Order delivery will retry after {ErrorType}", error.GetType().Name);
            await Task.Delay(1000, token);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, token);
        }
    }

    private static string? ReadHeader(IDictionary<string, object?>? headers, string name) =>
        headers is not null && headers.TryGetValue(name, out var value) && value is byte[] bytes
            ? Encoding.UTF8.GetString(bytes) : null;
}
