using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Commerce.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

[Collection(PurchaseCollection.Name)]
public sealed partial class PurchaseHttpTests(PurchaseFixture fixture, ITestOutputHelper output)
{
    private const string Orders = "/api/v1/orders";
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PurchaseCommitsSnapshotsReservationAndOutboxEvenWithoutRabbitMq()
    {
        await using var setup = await CreateStock(2);
        using var customer = await setup.Host.SignInAsync("user1");
        var result = await Read(await Buy(customer, setup.Variant, 2, "checkout-1"), HttpStatusCode.Created);
        Assert.Equal("PendingPayment", result.Body.GetProperty("status").GetString());
        Assert.Equal(Now, result.Body.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(Now.AddMinutes(30), result.Body.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(79.80m, result.Body.GetProperty("total").GetDecimal());
        Assert.Equal("Active", result.Body.GetProperty("reservationState").GetString());
        Assert.Equal("Linen Midi", result.Body.GetProperty("item").GetProperty("productName").GetString());

        await using var database = Open(setup);
        var counts = await Counts(database, setup.Variant);
        Assert.Equal(new PurchaseCounts(2, 2, 2, 1, 1, 1), counts);
        var message = await database.Database.SqlQuery<string>($"SELECT payload::text AS \"Value\" FROM outbox_messages WHERE type = 'PaymentRequested'").SingleAsync();
        using var payload = JsonDocument.Parse(message);
        Assert.Equal(result.Id, payload.RootElement.GetProperty("orderId").GetGuid());
        var owner = await database.Database.SqlQuery<Guid>($"SELECT customer_id AS \"Value\" FROM orders WHERE id = {result.Id}").SingleAsync();
        var me = await Read(await customer.GetAsync("/api/v1/auth/me"));
        Assert.Equal(me.Id, owner);

        using var admin = await setup.Host.SignInAsync();
        await Read(await Update(admin, $"{Products}/{setup.Product}/variants/{setup.Variant}", VariantBody("NEW-SKU", 52m),
            setup.VariantETag));
        var product = await Read(await admin.GetAsync($"{Products}/{setup.Product}"));
        await Read(await Update(admin, $"{Products}/{setup.Product}", ProductBody(setup.Category, "Updated name"), product.ETag));

        var replay = await Read(await Buy(customer, setup.Variant, 2, "checkout-1"));
        Assert.Equal(result.Body.GetRawText(), replay.Body.GetRawText());
        await Problem(await Buy(customer, setup.Variant, 1, "checkout-1"), HttpStatusCode.Conflict, "idempotency_conflict");
        await Problem(await Buy(customer, setup.Variant, 1, "new-key"), HttpStatusCode.Conflict, "sold_out");
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("inventory_reservations")]
    [InlineData("outbox_messages")]
    public async Task FailedWriteRollsBackStockAndAllowsAnIdenticalRetry(string table)
    {
        await using var setup = await CreateStock(1);
        using var customer = await setup.Host.SignInAsync("user1");
        await using var database = Open(setup);
        await database.Database.ExecuteSqlAsync($"""
            CREATE FUNCTION reject_write() RETURNS trigger LANGUAGE plpgsql AS
            'BEGIN RAISE EXCEPTION ''purchase test rejected a write''; END';
            """);
        #pragma warning disable EF1002
        await database.Database.ExecuteSqlRawAsync($"CREATE TRIGGER reject_write BEFORE INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION reject_write()");
        using var rejected = await Buy(customer, setup.Variant, 1, "retry-after-rollback");
        Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
        Assert.Equal(new PurchaseCounts(1, 0, 1, 0, 0, 0), await Counts(database, setup.Variant));
        await database.Database.ExecuteSqlRawAsync($"DROP TRIGGER reject_write ON {table}");
        #pragma warning restore EF1002
        await Read(await Buy(customer, setup.Variant, 1, "retry-after-rollback"), HttpStatusCode.Created);
        Assert.Equal(new PurchaseCounts(1, 1, 2, 1, 1, 1), await Counts(database, setup.Variant));
    }

    [Fact]
    public async Task EndpointRequiresCustomerAndValidRequestAndVariant()
    {
        await using var setup = await CreateStock(2);
        using var guest = setup.Host.CreateClient();
        using var admin = await setup.Host.SignInAsync();
        using var customer = await setup.Host.SignInAsync("user1");
        await Problem(await Buy(guest, setup.Variant, 1, "anonymous"), HttpStatusCode.Unauthorized, "unauthenticated");
        await Problem(await Buy(admin, setup.Variant, 1, "admin"), HttpStatusCode.Forbidden, "forbidden");
        await Problem(await Buy(customer, setup.Variant, 1, null), HttpStatusCode.BadRequest, "idempotency_key_required");
        await Problem(await Buy(customer, setup.Variant, 1, "a,b"), HttpStatusCode.BadRequest, "validation_failed");
        foreach (var invalid in new[] { 0, -1, 101, int.MaxValue })
        {
            await Problem(await Buy(customer, setup.Variant, invalid, "invalid"), HttpStatusCode.BadRequest, "validation_failed");
        }

        await Problem(await Buy(customer, Guid.Empty, 1, "empty"), HttpStatusCode.BadRequest, "validation_failed");
        await Problem(await Buy(customer, Guid.NewGuid(), 1, "missing"), HttpStatusCode.NotFound, "not_found");
        using var archived = await Delete(admin, $"{Products}/{setup.Product}/variants/{setup.Variant}", setup.VariantETag);
        Assert.Equal(HttpStatusCode.NoContent, archived.StatusCode);
        await Problem(await Buy(customer, setup.Variant, 1, "inactive"), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task CustomerKeysAreIndependentAndACommittedResponseCanBeLost()
    {
        await using var setup = await CreateStock(2);
        using var first = await setup.Host.SignInAsync("user1");
        using var second = await setup.Host.SignInAsync("user2");
        using var discarded = await Buy(first, setup.Variant, 1, "opaque");
        Assert.Equal(HttpStatusCode.Created, discarded.StatusCode);
        var other = await Read(await Buy(second, setup.Variant, 1, "opaque"), HttpStatusCode.Created);
        var retry = await Read(await Buy(first, setup.Variant, 1, "opaque"));
        Assert.NotEqual(other.Id, retry.Id);
        await using var database = Open(setup);
        Assert.Equal(new PurchaseCounts(2, 2, 3, 2, 2, 2), await Counts(database, setup.Variant));
    }

    private async Task<PurchaseSetup> CreateStock(int amount, string? redis = null)
    {
        var host = await StartAsync(fixture.Postgres, redis: redis ?? fixture.RedisConnection, purchaseTime: Now);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id);
        var variant = await Read(await admin.PostAsJsonAsync($"{Products}/{product.Id}/variants", VariantBody("PUR-1")), HttpStatusCode.Created);
        if (amount > 0)
        {
            await Read(await InventoryHttpTests.Adjust(admin, variant.Id, amount, "\"0\""));
        }
        return new PurchaseSetup(host, category.Id, product.Id, variant.Id, variant.ETag);
    }

    private static async Task<HttpResponseMessage> Buy(HttpClient client, Guid variant, int quantity, string? key,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Orders)
        {
            Content = JsonContent.Create(new { variantId = variant, quantity, unitPrice = 0.01m, status = "Paid", customerId = Guid.Empty })
        };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request, cancellationToken);
    }

    private static CommerceDbContext Open(PurchaseSetup setup) => new(new DbContextOptionsBuilder<CommerceDbContext>()
        .UseNpgsql(setup.Host.DatabaseConnectionString).Options);

    private static Task<PurchaseCounts> Counts(CommerceDbContext database, Guid variant) => database.Database
        .SqlQuery<PurchaseCounts>($"""
            SELECT on_hand AS "OnHand", reserved AS "Reserved", version AS "Version",
                (SELECT count(*) FROM orders) AS "Orders",
                (SELECT count(*) FROM inventory_reservations) AS "Reservations",
                (SELECT count(*) FROM outbox_messages WHERE type = 'PaymentRequested' AND published_at IS NULL) AS "Outbox"
            FROM inventory WHERE variant_id = {variant}
            """).SingleAsync();

    private sealed record PurchaseCounts(int OnHand, int Reserved, long Version, long Orders, long Reservations, long Outbox);
    private sealed record PurchaseSetup(CatalogTestHost Host, Guid Category, Guid Product, Guid Variant, string? VariantETag) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }
}
