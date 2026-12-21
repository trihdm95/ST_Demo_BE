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
    {
        var trace = Activity.Current;
        return new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = "PaymentRequested",
            Payload = JsonSerializer.Serialize(new { orderId = order.Id }),
            CreatedAt = order.CreatedAt,
            AvailableAt = order.CreatedAt,
            TraceParent = trace?.IdFormat == ActivityIdFormat.W3C ? trace.Id : null,
            TraceState = trace?.TraceStateString
        };
    }
}
