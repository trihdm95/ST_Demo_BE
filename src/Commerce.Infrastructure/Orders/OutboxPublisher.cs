using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Commerce.Infrastructure.Orders;

public sealed class OutboxPublisher(CommerceDbContext database, ILogger<OutboxPublisher> logger)
{
    public const string Exchange = "commerce.orders";
    public const string Queue = "commerce.orders.worker";
    private const string Route = "order";
    private const string DeadExchange = "commerce.orders.dead";
    private const string DeadQueue = "commerce.orders.dead";

    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken, int maxAttempts = 5)
    {
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, cancellationToken: cancellationToken);
        await channel.ExchangeDeclareAsync(DeadExchange, ExchangeType.Direct, durable: true, cancellationToken: cancellationToken);
        await channel.QueueDeclareAsync(DeadQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: cancellationToken);
        await channel.QueueBindAsync(DeadQueue, DeadExchange, Route, cancellationToken: cancellationToken);
        await channel.QueueDeclareAsync(Queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-delivery-limit"] = maxAttempts,
                ["x-dead-letter-exchange"] = DeadExchange,
                ["x-dead-letter-routing-key"] = Route,
                ["x-overflow"] = "reject-publish",
                ["x-dead-letter-strategy"] = "at-least-once"
            }, cancellationToken: cancellationToken);
        await channel.QueueBindAsync(Queue, Exchange, Route, cancellationToken: cancellationToken);
    }

    public async Task<bool> PublishNextAsync(IChannel channel, CancellationToken cancellationToken)
    {
        database.ChangeTracker.Clear();
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var batch = await database.Outbox.FromSql($"""
            SELECT * FROM outbox_messages WHERE published_at IS NULL AND available_at <= statement_timestamp()
            ORDER BY available_at, id LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        if (batch.Count == 0) return false;

        var message = batch[0];
        var headers = new Dictionary<string, object?>();
        if (message.TraceParent is not null) headers["traceparent"] = message.TraceParent;
        if (message.TraceState is not null) headers["tracestate"] = message.TraceState;
        var properties = new BasicProperties
        {
            MessageId = message.Id.ToString("D"),
            Type = message.Type,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = headers
        };

        using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        confirmation.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await channel.BasicPublishAsync(Exchange, Route, mandatory: true, properties,
                Encoding.UTF8.GetBytes(message.Payload), confirmation.Token);
            message.MarkPublished(DateTimeOffset.UtcNow);
        }
        catch (Exception error) when (error is PublishException or AlreadyClosedException or IOException or TimeoutException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            message.Retry(DateTimeOffset.UtcNow);
            logger.LogWarning("Publication for {MessageId} deferred after {FailureType}", message.Id, error.GetType().Name);
        }

        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
