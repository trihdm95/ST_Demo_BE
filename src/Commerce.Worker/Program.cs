using Commerce.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddCommerceInfrastructure(builder.Configuration);
builder.AddCommerceTelemetry("commerce-worker");

using var host = builder.Build();
await host.RunAsync();
