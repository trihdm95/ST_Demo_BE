using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace Commerce.Infrastructure;

public static class CommerceTelemetry
{
    public static OpenTelemetryBuilder AddCommerceTelemetry(this IHostApplicationBuilder builder, string serviceName)
    {
        builder.Services.AddSerilog((_, logger) => logger
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Extensions.Diagnostics.HealthChecks", LogEventLevel.Fatal)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("ServiceName", serviceName)
            .WriteTo.Console(new RenderedCompactJsonFormatter()));

        var exportOtlp = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var consoleTraces = builder.Environment.IsDevelopment()
            && builder.Configuration.GetValue<bool>("Telemetry:ConsoleTraces");

        return builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithMetrics(metrics =>
            {
                metrics.AddMeter("Npgsql");
                if (exportOtlp)
                {
                    metrics.AddOtlpExporter();
                }
            })
            .WithTracing(tracing =>
            {
                tracing.AddHttpClientInstrumentation(options => options.RecordException = false)
                    .AddNpgsql();

                if (consoleTraces)
                {
                    tracing.AddConsoleExporter();
                }

                if (exportOtlp)
                {
                    tracing.AddOtlpExporter();
                }
            });
    }
}
