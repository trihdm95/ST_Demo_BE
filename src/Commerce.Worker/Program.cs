using Commerce.Infrastructure;
using Commerce.Infrastructure.Orders;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddCommerceInfrastructure(builder.Configuration);
builder.Services.AddHostedService<AdmissionReconciliation>();
builder.Services.AddHostedService<RabbitOrderWorker>();
builder.Services.AddHostedService<OrderExpiration>();
builder.AddCommerceTelemetry("commerce-worker")
    .WithMetrics(metrics => metrics.AddMeter(PurchaseTelemetry.Name))
    .WithTracing(tracing => tracing.AddSource(PurchaseTelemetry.Name, "Commerce.OrderMessaging"));

using var host = builder.Build();
await host.RunAsync();
