using Commerce.Application.Inventory;
using Commerce.Domain.Catalog;
using Commerce.Domain.Inventory;
using Commerce.Infrastructure;
using Commerce.Infrastructure.Inventory;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit.Abstractions;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class InventoryTransactionTests(AuthDatabaseFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task ReserveReleaseAndConfirmProtectQuantitiesAndMonotonicVersions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var seed = await SeedAsync(10, token);
        await using var database = seed.Open();
        var store = Store(database);
        Assert.Equal(InventoryOutcome.UnavailableVariant, (await store.ReserveAsync(Guid.NewGuid(), 1, token)).Outcome);
        Assert.Equal(InventoryOutcome.InvalidQuantity, (await store.ReserveAsync(seed.VariantId, 0, token)).Outcome);
        AssertStock(Applied(await store.ReserveAsync(seed.VariantId, 8, token)), 10, 8, 2, 1);
        Assert.Equal(InventoryOutcome.InsufficientAvailable, (await store.ReserveAsync(seed.VariantId, 3, token)).Outcome);
        Assert.Equal(InventoryOutcome.BelowReserved, (await store.AdjustAsync(seed.VariantId, -3, [1], token)).Outcome);
        Assert.Equal(InventoryOutcome.InsufficientReserved, (await store.ReleaseAsync(seed.VariantId, 9, token)).Outcome);
        Assert.Equal(InventoryOutcome.InsufficientReserved, (await store.ConfirmAsync(seed.VariantId, 9, token)).Outcome);
        AssertStock(Applied(await store.ReleaseAsync(seed.VariantId, 3, token)), 10, 5, 5, 2);
        AssertStock(Applied(await store.ConfirmAsync(seed.VariantId, 2, token)), 8, 3, 5, 3);
        AssertStock(await ReadAsync(seed, token), 8, 3, 5, 3);
    }

    [Theory]
    [InlineData("reserve")]
    [InlineData("release")]
    [InlineData("confirm")]
    public async Task CallerTransactionControlsVisibilityAndRollback(string operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var seed = await SeedAsync(10, token);
        await using var database = seed.Open();
        var store = Store(database);
        var before = Applied(await store.ReserveAsync(seed.VariantId, 4, token));

        await using var transaction = await database.Database.BeginTransactionAsync(token);
        var changed = Applied(await (operation switch
        {
            "reserve" => store.ReserveAsync(seed.VariantId, 2, token),
            "release" => store.ReleaseAsync(seed.VariantId, 2, token),
            _ => store.ConfirmAsync(seed.VariantId, 2, token)
        }));
        Assert.Equal(before.Version + 1, changed.Version);
        Assert.Equal(transaction.TransactionId, database.Database.CurrentTransaction?.TransactionId);
        Assert.Equal(changed.Version, (await store.FindAsync(seed.VariantId, token))!.Version);
        AssertStock(await ReadAsync(seed, token), before.OnHand, before.Reserved, before.Available, before.Version);
        await transaction.RollbackAsync(token);
        AssertStock(await ReadAsync(seed, token), before.OnHand, before.Reserved, before.Available, before.Version);
    }

    [Theory]
    [InlineData("category")]
    [InlineData("product")]
    [InlineData("variant")]
    public async Task InactiveCatalogBlocksOnlyNewReservations(string inactive)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var seed = await SeedAsync(10, token);
        await using var database = seed.Open();
        var store = Store(database);
        AssertStock(Applied(await store.ReserveAsync(seed.VariantId, 6, token)), 10, 6, 4, 1);
        switch (inactive)
        {
            case "category":
                (await database.Categories.SingleAsync(token)).Deactivate();
                break;
            case "product":
                (await database.Products.SingleAsync(token)).Deactivate();
                break;
            default:
                (await database.ProductVariants.SingleAsync(token)).Deactivate();
                break;
        }

        await database.SaveChangesAsync(token);
        Assert.Equal(InventoryOutcome.UnavailableVariant, (await store.ReserveAsync(seed.VariantId, 1, token)).Outcome);
        AssertStock(Applied(await store.ReleaseAsync(seed.VariantId, 2, token)), 10, 4, 6, 2);
        AssertStock(Applied(await store.ConfirmAsync(seed.VariantId, 2, token)), 8, 2, 6, 3);
        AssertStock(Applied(await store.AdjustAsync(seed.VariantId, 1, [3], token)), 9, 2, 7, 4);
    }

    [Fact]
    public async Task ReservationRechecksAVariantDeactivatedWhileTheStockRequestWaits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var seed = await SeedAsync(10, token);
        await using var owner = seed.Open();
        await using var transaction = await owner.Database.BeginTransactionAsync(token);
        (await owner.ProductVariants.SingleAsync(token)).Deactivate();
        await owner.SaveChangesAsync(token);

        await using var contender = seed.Open();
        await contender.Database.OpenConnectionAsync(token);
        var reserve = Store(contender).ReserveAsync(seed.VariantId, 1, token);
        await VerifyWaitingAsync(seed, contender, reserve, token);
        await transaction.CommitAsync(token);

        Assert.Equal(InventoryOutcome.UnavailableVariant, (await reserve).Outcome);
        AssertStock(await ReadAsync(seed, token), 10, 0, 10, 0);
    }

    [Theory]
    [InlineData("adjust")]
    [InlineData("release")]
    [InlineData("confirm")]
    public async Task CompetingOperationsReadCommittedStockAfterGenuineLockWait(string firstOperation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var seed = await SeedAsync(10, token);
        await using var owner = seed.Open();
        var first = Store(owner);
        AssertStock(Applied(await first.ReserveAsync(seed.VariantId, 8, token)), 10, 8, 2, 1);
        await using var transaction = await owner.Database.BeginTransactionAsync(token);
        await using var contender = seed.Open();
        await contender.Database.OpenConnectionAsync(token);
        var second = Store(contender);

        Task<InventoryChange> waiting;
        if (firstOperation == "adjust")
        {
            Applied(await first.ReserveAsync(seed.VariantId, 1, token));
            waiting = second.AdjustAsync(seed.VariantId, -2, [1], token);
        }
        else
        {
            Applied(await (firstOperation == "release" ? first.ReleaseAsync(seed.VariantId, 4, token)
                : first.ConfirmAsync(seed.VariantId, 4, token)));
            waiting = second.ReserveAsync(seed.VariantId, firstOperation == "release" ? 5 : 2, token);
        }

        await VerifyWaitingAsync(seed, contender, waiting, token);
        await transaction.CommitAsync(token);
        var result = await waiting;

        if (firstOperation == "adjust")
        {
            Assert.Equal(InventoryOutcome.VersionConflict, result.Outcome);
            AssertStock(await ReadAsync(seed, token), 10, 9, 1, 2);
            output.WriteLine("Held reservation vs adjustment: adjustment rejected as stale. O=10 R=9 A=1 V=2.");
        }
        else if (firstOperation == "release")
        {
            AssertStock(Applied(result), 10, 9, 1, 3);
            output.WriteLine("Held release vs reservation: both applied. O=10 R=9 A=1 V=3.");
        }
        else
        {
            AssertStock(Applied(result), 6, 6, 0, 3);
            output.WriteLine("Held confirmation vs reservation: both applied. O=6 R=6 A=0 V=3.");
        }
    }

    [Fact]
    public async Task PostgreSqlContentionRejectsExactlyAllAttemptsBeyond100Units()
    {
        int[] quantities = Enumerable.Repeat(1, 500).ToArray();
        var successes = await ContendAsync("One unit", quantities, concurrency: 32);
        Assert.Equal(100, successes);
    }

    [Fact]
    public async Task PostgreSqlMixedQuantitiesConsumeExactlyTheAvailableUnits()
    {
        var quantities = Enumerable.Range(0, 160).Select(index => index % 4 == 0 ? 3 : 1).ToArray();
        await ContendAsync("Mixed quantities", quantities, concurrency: 16);
    }

    private async Task<int> ContendAsync(string name, int[] quantities, int concurrency)
    {
        const int initial = 100;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        var seed = await SeedAsync(initial, token);
        var outcomes = new InventoryOutcome[quantities.Length];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participants = 0;

        await Parallel.ForEachAsync(Enumerable.Range(0, quantities.Length), new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = concurrency
        }, async (index, cancellationToken) =>
        {
            await using var database = seed.Open();
            await database.Database.OpenConnectionAsync(cancellationToken);
            if (Interlocked.Increment(ref participants) == concurrency) ready.TrySetResult();
            await ready.Task.WaitAsync(cancellationToken);
            outcomes[index] = (await Store(database).ReserveAsync(seed.VariantId, quantities[index], cancellationToken)).Outcome;
        });

        var successes = outcomes.Count(outcome => outcome == InventoryOutcome.Applied);
        var expectedRejections = outcomes.Count(outcome => outcome == InventoryOutcome.InsufficientAvailable);
        var reservedUnits = quantities.Where((_, index) => outcomes[index] == InventoryOutcome.Applied).Sum();
        Assert.Equal(quantities.Length, successes + expectedRejections);
        Assert.Equal(initial, reservedUnits);
        var final = await ReadAsync(seed, token);
        AssertStock(final, initial, initial, 0, successes);
        output.WriteLine($"{name}: initial O={initial} R=0 A={initial}, attempts={quantities.Length}, concurrency={concurrency}, success={successes}, insufficient={expectedRejections}, unexpected=0, O={final.OnHand} R={final.Reserved} A={final.Available} V={final.Version}.");
        return successes;
    }

    private async Task<Seed> SeedAsync(int onHand, CancellationToken cancellationToken)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await database.Database.MigrateAsync(cancellationToken);
        var time = DateTimeOffset.UnixEpoch;
        var category = new Category("Test stock", "test-stock", true, time);
        var product = new Product(category.Id, "Test product", "Test product", CatalogRules.EmptyAttributes, true, time);
        var variant = new ProductVariant(product.Id, "CONTENTION-1", "Test variant", 10m, CatalogRules.EmptyAttributes, true, time);
        database.AddRange(category, product, variant, new InventoryStock(variant.Id, onHand, time));
        await database.SaveChangesAsync(cancellationToken);
        return new Seed(database.Database.GetConnectionString()!, variant.Id);
    }

    private static async Task VerifyWaitingAsync(Seed seed, CommerceDbContext contender, Task<InventoryChange> operation,
        CancellationToken cancellationToken)
    {
        await using var observer = new NpgsqlConnection(seed.ConnectionString);
        await observer.OpenAsync(cancellationToken);
        await using var blocks = new NpgsqlCommand("SELECT cardinality(pg_blocking_pids(@pid)) > 0", observer);
        blocks.Parameters.AddWithValue("pid", ((NpgsqlConnection)contender.Database.GetDbConnection()).ProcessID);
        while (!operation.IsCompleted)
        {
            if (await blocks.ExecuteScalarAsync(cancellationToken) is true) return;
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }

        Assert.Fail("The competing operation completed before PostgreSQL blocked it.");
    }

    private static InventoryStore Store(CommerceDbContext database) => new(database, TimeProvider.System);

    private static async Task<InventoryView> ReadAsync(Seed seed, CancellationToken cancellationToken)
    {
        await using var database = seed.Open();
        return Assert.IsType<InventoryView>(await Store(database).FindAsync(seed.VariantId, cancellationToken));
    }

    private static InventoryView Applied(InventoryChange result)
    {
        Assert.Equal(InventoryOutcome.Applied, result.Outcome);
        return Assert.IsType<InventoryView>(result.Stock);
    }

    private static void AssertStock(InventoryView stock, int onHand, int reserved, int available, long version)
    {
        Assert.Equal(onHand, stock.OnHand);
        Assert.Equal(reserved, stock.Reserved);
        Assert.Equal(available, stock.Available);
        Assert.Equal(version, stock.Version);
        Assert.InRange(stock.Reserved, 0, stock.OnHand);
    }

    private sealed record Seed(string ConnectionString, Guid VariantId)
    {
        public CommerceDbContext Open() => new(new DbContextOptionsBuilder<CommerceDbContext>().UseNpgsql(ConnectionString).Options);
    }
}
