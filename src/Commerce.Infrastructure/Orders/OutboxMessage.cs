using System.Diagnostics;
using System.Text.Json;
using Commerce.Domain.Orders;

namespace Commerce.Infrastructure.Orders;

public sealed class OutboxMessage
{
    private OutboxMessage() { }

    public Guid Id { get; private set; }
    public string Type { get; private set; } = null!;
    public string Payload { get; private set; } = null!;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset AvailableAt { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public int Attempts { get; private set; }
    public string? TraceParent { get; private set; }
    public string? TraceState { get; private set; }

    public static OutboxMessage PaymentRequested(PurchaseOrder order)
        => Create("PaymentRequested", new OrderMessage(order.Id), order.CreatedAt);

    internal static OutboxMessage Create(string type, OrderMessage payload, DateTimeOffset createdAt,
        DateTimeOffset? availableAt = null)
    {
        var trace = Activity.Current;
        return new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = type,
            Payload = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web),
            CreatedAt = createdAt,
            AvailableAt = availableAt ?? createdAt,
            TraceParent = trace?.IdFormat == ActivityIdFormat.W3C ? trace.Id : null,
            TraceState = trace?.TraceStateString
        };
    }

    internal void MarkPublished(DateTimeOffset time) => PublishedAt = time;

    internal void Retry(DateTimeOffset now)
    {
        if (Attempts < int.MaxValue) Attempts++;
        AvailableAt = now.AddSeconds(Math.Pow(2, Math.Min(Attempts, 6)));
    }
}

internal sealed record ProcessedOrderMessage(string Consumer, Guid MessageId, DateTimeOffset ProcessedAt);
