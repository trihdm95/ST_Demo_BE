using System.Data.Common;
using System.Net;
using Commerce.Domain.Inventory;
using Commerce.Infrastructure;
using Commerce.Infrastructure.Inventory;
using Commerce.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

public sealed partial class PurchaseHttpTests
{
    [Fact]
    public async Task OpenApiDocumentsRequiredIdempotencyHeaderAndBearerRole()
    {
        await using var host = await StartAsync(fixture.Postgres);
        using var guest = host.CreateClient();
        var document = (await Read(await guest.GetAsync("/openapi/v1.json"))).Body;
        var operation = document.GetProperty("paths").GetProperty(Orders).GetProperty("post");
        Assert.True(operation.GetProperty("security")[0].TryGetProperty("Bearer", out _));
        var header = operation.GetProperty("parameters").EnumerateArray().Single(parameter =>
            parameter.GetProperty("name").GetString() == "Idempotency-Key");
        Assert.Equal("header", header.GetProperty("in").GetString());
        Assert.True(header.TryGetProperty("required", out var required) && required.GetBoolean());
    }

    [Fact]
    public async Task RedisCommandCanTimeOutAfterSendingAndRetryReusesTheDebit()
    {
        await using var setup = await CreateStock(3);
        using var customer = await setup.Host.SignInAsync("user1");
        await Read(await Buy(customer, setup.Variant, 1, "initialize"), HttpStatusCode.Created);
        using var connection = await fixture.ConnectRedisAsync(admin: true);
        var redis = connection.GetDatabase();
        var key = Gate(setup.Variant);
        await redis.ExecuteAsync("CLIENT", "PAUSE", 5000, "ALL");
        await Problem(await Buy(customer, setup.Variant, 1, "timeout"), HttpStatusCode.ServiceUnavailable, "purchase_temporarily_unavailable");

        await using var database = Open(setup);
        Assert.Equal(new PurchaseCounts(3, 1, 2, 1, 1, 1), await Counts(database, setup.Variant));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await WaitForBudget(redis, key, 1, deadline.Token);
        await Read(await Buy(customer, setup.Variant, 1, "timeout"), HttpStatusCode.Created);
        Assert.Equal(1, (int)await redis.HashGetAsync(key, "budget"));
        Assert.Equal(new PurchaseCounts(3, 2, 3, 2, 2, 2), await Counts(database, setup.Variant));
    }

    [Fact]
    public async Task InterruptedPurchaseIsRecoveredWhileConcurrentAdmissionsStayFenced()
    {
        await using var setup = await CreateStock(2);
        using var customer = await setup.Host.SignInAsync("user1");
        await Read(await Buy(customer, setup.Variant, 1, "warm"), HttpStatusCode.Created);
        using var connection = await fixture.ConnectRedisAsync();
        var redis = connection.GetDatabase();
        var key = Gate(setup.Variant);
        var oldGeneration = Guid.ParseExact((string)(await redis.HashGetAsync(key, "generation"))!, "N");

        await using var database = Open(setup);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using (var transaction = await database.Database.BeginTransactionAsync(deadline.Token))
        {
            await database.Database.SqlQuery<Guid>($"""
                SELECT variant_id AS "Value" FROM inventory WHERE variant_id = {setup.Variant} FOR UPDATE
                """).ToListAsync(deadline.Token);
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var request = Buy(customer, setup.Variant, 1, "interrupted", interrupted.Token);
            await WaitForBudget(redis, key, 0, deadline.Token);
            await interrupted.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            await transaction.RollbackAsync(deadline.Token);
        }
        Assert.Equal(new PurchaseCounts(2, 1, 2, 1, 1, 1), await Counts(database, setup.Variant));

        Assert.True(await redis.KeyDeleteAsync(key));
        await using var worker = setup.Host.Services.CreateAsyncScope();
        var sweep = worker.ServiceProvider.GetRequiredService<AdmissionRecovery>().SweepAsync(null, deadline.Token);
        var workload = RunContention(customer, setup.Variant, 20, 8, duplicate: false);
        await Task.WhenAll(sweep, workload);
        Assert.Equal((1, 0, 19, 0, 0), await workload);
        var newGeneration = Guid.ParseExact((string)(await redis.HashGetAsync(key, "generation"))!, "N");
        Assert.NotEqual(oldGeneration, newGeneration);
        var oldAdmission = await worker.ServiceProvider.GetRequiredService<InventoryStore>()
            .ReserveAsync(setup.Variant, 1, deadline.Token, oldGeneration);
        Assert.Equal(InventoryOutcome.StaleAdmission, oldAdmission.Outcome);
        Assert.Equal(RecoveryOutcome.Ready, await worker.ServiceProvider.GetRequiredService<AdmissionRecovery>()
            .RefreshAsync(setup.Variant, deadline.Token));
        Assert.Equal(0, (int)await redis.HashGetAsync(key, "budget"));
        Assert.Equal(new PurchaseCounts(2, 2, 3, 2, 2, 2), await Counts(database, setup.Variant));
    }

    [Fact]
    public async Task PostgresUnavailableReturnsTemporaryErrorAndRetryCanCommit()
    {
        await using var setup = await CreateStock(1);
        using var customer = await setup.Host.SignInAsync("user1");
        await Problem(await Buy(customer, setup.Variant, 2, "warm"), HttpStatusCode.Conflict, "sold_out");
        var fault = new DatabaseConnectionFault();
        await using var unavailable = setup.Host.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddDbContext<CommerceDbContext>(options => options.AddInterceptors(fault))));
        using var disconnected = unavailable.CreateClient();
        await SignInAsync(disconnected, "user1");
        fault.Enabled = true;
        await Problem(await Buy(disconnected, setup.Variant, 1, "db-outage"), HttpStatusCode.ServiceUnavailable, "purchase_temporarily_unavailable");
        await using var database = Open(setup);
        Assert.Equal(new PurchaseCounts(1, 0, 1, 0, 0, 0), await Counts(database, setup.Variant));
        await Read(await Buy(customer, setup.Variant, 1, "db-outage"), HttpStatusCode.Created);
        Assert.Equal(new PurchaseCounts(1, 1, 2, 1, 1, 1), await Counts(database, setup.Variant));
    }

    [Fact]
    public async Task LostDatabaseCommitAcknowledgementIsResolvedThroughTheCommittedKey()
    {
        await using var setup = await CreateStock(2);
        var fault = new CommitAcknowledgementFault();
        await using var host = setup.Host.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddDbContext<CommerceDbContext>(options => options.AddInterceptors(fault))));
        using var customer = host.CreateClient();
        await SignInAsync(customer, "user1");
        await Problem(await Buy(customer, setup.Variant, 3, "warm"), HttpStatusCode.Conflict, "sold_out");
        fault.Armed = true;
        var resolved = await Read(await Buy(customer, setup.Variant, 2, "lost-commit"));
        Assert.False(fault.Armed);
        Assert.Equal(resolved.Id, (await Read(await Buy(customer, setup.Variant, 2, "lost-commit"))).Id);
        await using var database = Open(setup);
        Assert.Equal(new PurchaseCounts(2, 2, 2, 1, 1, 1), await Counts(database, setup.Variant));
    }

    private static async Task WaitForBudget(IDatabase redis, RedisKey key, int expected, CancellationToken cancellationToken)
    {
        while ((int)await redis.HashGetAsync(key, "budget").WaitAsync(cancellationToken) != expected)
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    private sealed class DatabaseConnectionFault : DbConnectionInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Enabled) throw new NpgsqlException("Injected connection loss", new IOException("Connection lost"));
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CommitAcknowledgementFault : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!Armed) return Task.CompletedTask;
            Armed = false;
            throw new NpgsqlException("Injected lost COMMIT acknowledgement", new IOException("Connection lost after commit"));
        }
    }
}
