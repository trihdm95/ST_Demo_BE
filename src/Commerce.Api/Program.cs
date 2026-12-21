using System.Diagnostics;
using Commerce.Api;
using Commerce.Api.Authentication;
using Commerce.Api.Catalog;
using Commerce.Api.Inventory;
using Commerce.Api.Orders;
using Commerce.Api.Realtime;
using Commerce.Domain.Users;
using Commerce.Infrastructure;
using Commerce.Infrastructure.Catalog;
using Commerce.Infrastructure.Inventory;
using Commerce.Infrastructure.Orders;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Prometheus;
using Serilog;
using Serilog.Events;

var initializeDatabase = args is ["--initialize-database"];
var builder = WebApplication.CreateBuilder(initializeDatabase ? [] : args);
builder.Services.AddCommerceInfrastructure(builder.Configuration);
builder.Services.AddSingleton<IPasswordHasher<UserAccount>, PasswordHasher<UserAccount>>();
builder.Services.AddCommerceAuthentication(builder.Configuration);
builder.Services.AddSignalR();
builder.Services.AddSingleton<WatchLists>();
builder.Services.AddHostedService<RealtimeUpdates>();
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://127.0.0.1:5173"];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()
        .WithExposedHeaders("ETag", "Retry-After", "Location")));
builder.Services.AddKeyedSingleton<TimeProvider>("Purchase", (services, _) => services.GetRequiredService<TimeProvider>());
builder.Services.AddScoped<PurchaseService>();
builder.Services.AddSingleton<ImageStorage>();
builder.Services.AddOptions<FormOptions>().Configure<ImageStorage>((options, images) =>
    options.MultipartBodyLengthLimit = images.MaxBytes + 64 * 1024);
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    var problem = context.ProblemDetails;
    problem.Extensions.TryAdd("traceId", Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier);
    var code = problem.Status switch
    {
        400 => "validation_failed",
        401 => "unauthenticated",
        403 => "forbidden",
        404 => "not_found",
        429 => "rate_limited",
        _ => null
    };
    if (code is not null)
    {
        problem.Extensions.TryAdd("code", code);
    }
});
var healthTimeout = TimeSpan.FromSeconds(3);
builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres", timeout: healthTimeout)
    .AddCheck<RedisHealthCheck>("redis", HealthStatus.Degraded, timeout: healthTimeout)
    .AddCheck<RabbitMqHealthCheck>("rabbitmq", HealthStatus.Degraded, timeout: healthTimeout);
builder.AddCommerceTelemetry("commerce-api")
    .WithMetrics(metrics => metrics.AddMeter("Microsoft.AspNetCore.Hosting", AuthenticationEndpoints.MeterName,
        InventoryStore.MeterName, PurchaseTelemetry.Name))
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation().AddSource(PurchaseTelemetry.Name));

var app = builder.Build();
if (initializeDatabase)
{
    await using (app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CommerceDbContext>();
        await UserDatabase.InitializeAsync(database,
            scope.ServiceProvider.GetRequiredService<IPasswordHasher<UserAccount>>(), app.Environment.EnvironmentName,
            app.Configuration.GetValue<bool>("DemoAccounts:Enabled"), TimeProvider.System);
        var seedCatalog = app.Configuration.GetValue<bool>("DemoCatalog:Enabled");
        await CatalogDemoData.SeedAsync(database, app.Environment.EnvironmentName, seedCatalog);
        await DemoImages.SeedAsync(database, scope.ServiceProvider.GetRequiredService<ImageStorage>(), app.Environment, seedCatalog);
        app.Logger.LogInformation("Database initialization completed");
    }

    return;
}

_ = app.Services.GetRequiredService<JwtTokens>();

app.UseSerilogRequestLogging(options =>
{
    options.GetLevel = (context, _, exception) => exception is not null || context.Response.StatusCode >= 500
        ? LogEventLevel.Error
        : context.Request.Path == "/api/v1/orders" && context.Response.StatusCode == 409
            ? LogEventLevel.Debug : LogEventLevel.Information;
    options.EnrichDiagnosticContext = (diagnostics, context) =>
        diagnostics.Set("CorrelationId", context.TraceIdentifier);
});

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapCommerceAuthentication();
app.MapCatalog();
app.MapInventory();
app.MapPurchase();
app.MapOrderQueries();
app.MapHub<InventoryHub>("/hubs/inventory");
app.MapHub<OrderHub>("/hubs/orders", options => options.CloseOnAuthenticationExpiration = true);

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = HealthResponse.WriteAsync
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    ResponseWriter = HealthResponse.WriteAsync
});

if (app.Environment.IsDevelopment())
{
    // The Prometheus adapter starts listening to .NET meters on the first collection.
    await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(Stream.Null);
    app.MapMetrics().ExcludeFromDescription();
}

if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Demo"))
{
    app.MapOpenApi();
}

app.Run();

public partial class Program;
