using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Commerce.Infrastructure.Orders;

public sealed class PurchaseSettings(IConfiguration configuration, IHostEnvironment environment)
{
    public TimeSpan ReservationDuration { get; } = configuration.GetValue<int>("Purchase:ReservationSeconds") is var seconds && seconds != 0
        ? Read(configuration, "ReservationSeconds", 0, 86_400, TimeSpan.FromSeconds)
        : Read(configuration, "ReservationMinutes", 30, 1440, TimeSpan.FromMinutes);
    public TimeSpan GateLifetime { get; } = Read(configuration, "GateSeconds", 60, 300, TimeSpan.FromSeconds);
    public bool UseRedis { get; } = (configuration["Purchase:AdmissionMode"] ?? "Redis") switch
    {
        "Redis" => true,
        "Postgres" when environment.IsDevelopment() || environment.IsEnvironment("Demo") => false,
        _ => throw new InvalidOperationException("Purchase:AdmissionMode must be Redis, or Postgres in a local demo.")
    };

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
