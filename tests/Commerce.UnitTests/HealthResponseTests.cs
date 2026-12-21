using System.Text.Json;
using Commerce.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Commerce.UnitTests;

public sealed class HealthResponseTests
{
    [Theory]
    [InlineData(HealthStatus.Healthy)]
    [InlineData(HealthStatus.Degraded)]
    [InlineData(HealthStatus.Unhealthy)]
    public async Task WritesOnlyTheAggregateStatus(HealthStatus status)
    {
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;
        var entry = new HealthReportEntry(status, "Internal diagnosis", TimeSpan.Zero,
            new InvalidOperationException("Connection diagnostic"), null);
        var report = new HealthReport(new Dictionary<string, HealthReportEntry> { ["database"] = entry },
            TimeSpan.Zero);

        await HealthResponse.WriteAsync(context, report);

        body.Position = 0;
        using var response = await JsonDocument.ParseAsync(body);
        var property = Assert.Single(response.RootElement.EnumerateObject());
        Assert.Equal("status", property.Name);
        Assert.Equal(status.ToString(), property.Value.GetString());
    }
}
