using System.Net;
using StackExchange.Redis;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

public sealed partial class PurchaseHttpTests
{
    [Theory]
    [InlineData(500, 32, false, 100, 100, 0, 400, 0)]
    [InlineData(64, 32, true, 1, 1, 63, 0, 0)]
    public async Task ConcurrentPurchasesRespectTheStockBudgetAndCommittedKeys(int attempts, int concurrency, bool duplicate,
        int initial, int created, int replays, int soldOut, int unavailable)
    {
        await using var setup = await CreateStock(initial);
        using var customer = await setup.Host.SignInAsync("user1");
        await Problem(await Buy(customer, setup.Variant, 101, "warm-unused"), HttpStatusCode.BadRequest, "validation_failed");
        // An impossible quantity can warm the gate without consuming capacity when testing one unit.
        if (duplicate)
        {
            await Problem(await Buy(customer, setup.Variant, 2, "warm-duplicate"), HttpStatusCode.Conflict, "sold_out");
        }

        var results = await RunContention(customer, setup.Variant, attempts, concurrency, duplicate);
        await using var database = Open(setup);
        var counts = await Counts(database, setup.Variant);
        using var redis = await fixture.ConnectRedisAsync();
        var remaining = (long)await redis.GetDatabase().HashGetAsync(Gate(setup.Variant), "budget");
        WriteWorkload(initial, attempts, concurrency, results, counts, remaining);
        Assert.Equal((created, replays, soldOut, unavailable, 0), results);
        Assert.Equal(new PurchaseCounts(initial, created, created + 1, created, created, created), counts);
        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task RedisUnavailableRejectsNewContentionButPermitsCommittedReplayAndRecovers()
    {
        await using var setup = await CreateStock(5);
        using var customer = await setup.Host.SignInAsync("user1");
        var first = await Read(await Buy(customer, setup.Variant, 1, "committed"), HttpStatusCode.Created);
        await using var unavailable = new CatalogTestHost(setup.Host.DatabaseConnectionString, 100, "127.0.0.1:1", Now);
        using var outageCustomer = await unavailable.SignInAsync("user1");
        var results = await RunContention(outageCustomer, setup.Variant, 32, 8, duplicate: false);
        await using var database = Open(setup);
        var counts = await Counts(database, setup.Variant);
        WriteWorkload(5, 32, 8, results, counts, null);
        Assert.Equal((0, 0, 0, 32, 0), results);
        Assert.Equal(first.Id, (await Read(await Buy(outageCustomer, setup.Variant, 1, "committed"))).Id);
        Assert.Equal(new PurchaseCounts(5, 1, 2, 1, 1, 1), counts);
        await Read(await Buy(customer, setup.Variant, 4, "recovered"), HttpStatusCode.Created);
    }

    [Fact]
    public async Task EvictionAndAdministrativeAdjustmentsRestoreCapacityWithoutExpandingItTwice()
    {
        await using var setup = await CreateStock(1);
        using var customer = await setup.Host.SignInAsync("user1");
        using var admin = await setup.Host.SignInAsync();
        await Read(await Buy(customer, setup.Variant, 1, "first"), HttpStatusCode.Created);
        using var connection = await fixture.ConnectRedisAsync();
        var redis = connection.GetDatabase();
        var key = Gate(setup.Variant);
        await redis.KeyDeleteAsync(key);
        Assert.Equal(await redis.KeyExistsAsync(key), false);
        await Problem(await Buy(customer, setup.Variant, 1, "sold-out"), HttpStatusCode.Conflict, "sold_out");
        Assert.Equal(0, (int)await redis.HashGetAsync(key, "budget"));

        var stock = await Read(await admin.GetAsync($"{AdminCatalog}/inventory/{setup.Variant}"));
        await Read(await InventoryHttpTests.Adjust(admin, setup.Variant, 2, stock.ETag));
        await Read(await Buy(customer, setup.Variant, 1, "restocked"), HttpStatusCode.Created);
        Assert.Equal(1, (int)await redis.HashGetAsync(key, "budget"));
        await Read(await Buy(customer, setup.Variant, 1, "restocked"));
        Assert.Equal(1, (int)await redis.HashGetAsync(key, "budget"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task DriftingCapacityCannotOverridePostgresAndIsRepairedOnExpiration(int budget)
    {
        await using var setup = await CreateStock(2);
        using var customer = await setup.Host.SignInAsync("user1");
        await Read(await Buy(customer, setup.Variant, 1, "first"), HttpStatusCode.Created);
        using var connection = await fixture.ConnectRedisAsync();
        var redis = connection.GetDatabase();
        var key = Gate(setup.Variant);
        await redis.HashSetAsync(key, "budget", budget);
        await Problem(await Buy(customer, setup.Variant, budget == 0 ? 1 : 2, "drift"), HttpStatusCode.Conflict, "sold_out");
        await using var database = Open(setup);
        Assert.Equal(new PurchaseCounts(2, 1, 2, 1, 1, 1), await Counts(database, setup.Variant));

        await redis.KeyExpireAsync(key, TimeSpan.Zero);
        await Read(await Buy(customer, setup.Variant, 1, "after-expiry"), HttpStatusCode.Created);
        Assert.Equal(0, (int)await redis.HashGetAsync(key, "budget"));
    }

    private static RedisKey Gate(Guid variant) => $"purchase:admission:{{{variant:D}}}";

    private static async Task<(int Created, int Replays, int SoldOut, int Unavailable, int Unexpected)> RunContention(
        HttpClient customer, Guid variant, int attempts, int concurrency, bool duplicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var statuses = new HttpStatusCode[attempts];
        await Parallel.ForEachAsync(Enumerable.Range(0, attempts), new ParallelOptions
        {
            CancellationToken = timeout.Token,
            MaxDegreeOfParallelism = concurrency
        }, async (index, token) =>
        {
            using var response = await Buy(customer, variant, 1, duplicate ? "duplicate-key" : $"parallel-{index}", token);
            statuses[index] = response.StatusCode;
        });

        return (statuses.Count(code => code == HttpStatusCode.Created), statuses.Count(code => code == HttpStatusCode.OK),
            statuses.Count(code => code == HttpStatusCode.Conflict), statuses.Count(code => code == HttpStatusCode.ServiceUnavailable),
            statuses.Count(code => code is not (HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable)));
    }

    private void WriteWorkload(int initial, int attempts, int concurrency,
        (int Created, int Replays, int SoldOut, int Unavailable, int Unexpected) results, PurchaseCounts counts, long? budget) =>
        output.WriteLine($"Initial={initial} Attempts={attempts} Concurrent={concurrency} Created={results.Created} Replays={results.Replays} " +
            $"BusinessRejections={results.SoldOut} InfrastructureRejections={results.Unavailable} Unexpected={results.Unexpected} " +
            $"OnHand={counts.OnHand} Reserved={counts.Reserved} Available={counts.OnHand - counts.Reserved} " +
            $"Orders={counts.Orders} Reservations={counts.Reservations} Outbox={counts.Outbox} RedisBudget={budget?.ToString() ?? "unavailable"}");
}
