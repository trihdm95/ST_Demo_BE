using Microsoft.Extensions.Configuration;

namespace Commerce.Infrastructure.Orders;

public sealed class PurchaseSettings(IConfiguration configuration)
{
    public TimeSpan ReservationDuration { get; } = Read(configuration, "ReservationMinutes", 30, 1440, TimeSpan.FromMinutes);
    public TimeSpan GateLifetime { get; } = Read(configuration, "GateSeconds", 60, 300, TimeSpan.FromSeconds);

    private static TimeSpan Read(IConfiguration configuration, string name, int defaultValue, int maximum, Func<double, TimeSpan> unit)
    {
        var value = configuration.GetValue($"Purchase:{name}", defaultValue);
        if (value < 1 || value > maximum)
        {
            throw new InvalidOperationException($"Purchase:{name} must be in the range 1 to {maximum}.");
        }
        return unit(value);
    }
}
