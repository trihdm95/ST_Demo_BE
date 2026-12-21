using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Commerce.Api;

internal static class HealthResponse
{
    public static Task WriteAsync(HttpContext context, HealthReport report) =>
        context.Response.WriteAsJsonAsync(new { status = report.Status.ToString() }, context.RequestAborted);
}
