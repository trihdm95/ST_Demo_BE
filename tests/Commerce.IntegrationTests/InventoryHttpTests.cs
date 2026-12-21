using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class InventoryHttpTests(AuthDatabaseFixture fixture)
{
    private const string Inventory = AdminCatalog + "/inventory";

    [Fact]
    public async Task VariantCreationInitializesStockAndAdminCanListAndAdjustIt()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var (productId, variant) = await CreateVariant(admin);
        var stockPath = $"{Inventory}/{variant.Id}";
        var stock = await Read(await admin.GetAsync(stockPath));
        AssertStock(stock.Body, 0, 0, 0, 0);
        Assert.Equal("\"0\"", stock.ETag);
        var list = await Read(await admin.GetAsync($"{Inventory}?productId={productId}&pageSize=1"));
        Assert.Equal(1, list.Body.GetProperty("totalCount").GetInt32());
        Assert.Equal(variant.Id, list.Body.GetProperty("items")[0].GetProperty("variantId").GetGuid());

        await Problem(await Adjust(admin, variant.Id, 5, null), (HttpStatusCode)428, "precondition_required");
        await Problem(await Adjust(admin, variant.Id, 0, stock.ETag), HttpStatusCode.BadRequest, "validation_failed");
        await Problem(await Adjust(admin, variant.Id, -1, stock.ETag), HttpStatusCode.Conflict, "stock_below_reserved");
        var adjusted = await Read(await Adjust(admin, variant.Id, 8, stock.ETag));
        AssertStock(adjusted.Body, 8, 0, 8, 1);
        await Problem(await Adjust(admin, variant.Id, 5, stock.ETag), HttpStatusCode.PreconditionFailed, "version_conflict");
        await Problem(await Adjust(admin, variant.Id, int.MaxValue, adjusted.ETag), HttpStatusCode.BadRequest, "validation_failed");
        AssertStock((await Read(await admin.GetAsync(stockPath))).Body, 8, 0, 8, 1);
    }

    [Fact]
    public async Task PublicAvailabilityShowsCurrentStockWithoutLeakingAdministrativeQuantities()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        using var browser = host.CreateClient();
        var (productId, variant) = await CreateVariant(admin);
        var detailPath = $"{PublicCatalog}/products/{productId}";
        var availabilityPath = $"{detailPath}/availability";
        var metadata = await Read(await browser.GetAsync(detailPath));
        using var initial = await browser.GetAsync(availabilityPath);
        Assert.True(initial.Headers.CacheControl?.NoStore);
        Assert.Null(initial.Headers.ETag);
        AssertPublic((await Read(initial)).Body, variant.Id, 0, 0);

        var before = await Read(await admin.GetAsync($"{Inventory}/{variant.Id}"));
        await Read(await Adjust(admin, variant.Id, 5, before.ETag));
        AssertPublic((await Read(await browser.GetAsync(availabilityPath))).Body, variant.Id, 5, 1);
        Assert.Equal(metadata.ETag, (await Read(await browser.GetAsync(detailPath))).ETag);
        Assert.Equal(variant.ETag, (await Read(await admin.GetAsync($"{Products}/{productId}/variants/{variant.Id}"))).ETag);

        using var archived = await Delete(admin, $"{Products}/{productId}/variants/{variant.Id}", variant.ETag);
        Assert.Equal(HttpStatusCode.NoContent, archived.StatusCode);
        Assert.Empty((await Read(await browser.GetAsync(availabilityPath))).Body.GetProperty("variants").EnumerateArray());
        AssertStock((await Read(await admin.GetAsync($"{Inventory}/{variant.Id}"))).Body, 5, 0, 5, 1);
        var currentProduct = await Read(await admin.GetAsync($"{Products}/{productId}"));
        using var productArchived = await Delete(admin, $"{Products}/{productId}", currentProduct.ETag);
        Assert.Equal(HttpStatusCode.NoContent, productArchived.StatusCode);
        using var hidden = await browser.GetAsync(availabilityPath);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task RealStockRoutesRequireAdminAndPublicAvailabilityAllowsBothCustomersAndGuests()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        using var customer = await host.SignInAsync("user1");
        using var guest = host.CreateClient();
        var (productId, variant) = await CreateVariant(admin);
        foreach (var (client, expected) in new[] { (guest, HttpStatusCode.Unauthorized), (customer, HttpStatusCode.Forbidden) })
        {
            using var deniedRead = await client.GetAsync($"{Inventory}/{variant.Id}");
            using var deniedWrite = await Adjust(client, variant.Id, 1, "\"0\"");
            Assert.Equal(expected, deniedRead.StatusCode);
            Assert.Equal(expected, deniedWrite.StatusCode);
            using var allowed = await client.GetAsync($"{PublicCatalog}/products/{productId}/availability");
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var listed = await admin.GetAsync(Inventory);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        using var missing = await admin.GetAsync($"{Inventory}/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    internal static async Task<(Guid ProductId, CatalogResponse Variant)> CreateVariant(HttpClient admin)
    {
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id);
        var variant = await Read(await admin.PostAsJsonAsync($"{Products}/{product.Id}/variants", VariantBody("INV-1")), HttpStatusCode.Created);
        return (product.Id, variant);
    }

    internal static async Task<HttpResponseMessage> Adjust(HttpClient client, Guid variantId, int delta, string? version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Inventory}/{variantId}/adjustments")
        {
            Content = JsonContent.Create(new { delta })
        };
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", version);
        return await client.SendAsync(request);
    }

    private static void AssertStock(JsonElement stock, int onHand, int reserved, int available, long version)
    {
        Assert.Equal(onHand, stock.GetProperty("onHand").GetInt32());
        Assert.Equal(reserved, stock.GetProperty("reserved").GetInt32());
        Assert.Equal(available, stock.GetProperty("available").GetInt32());
        Assert.Equal(version, stock.GetProperty("version").GetInt64());
        Assert.Equal(TimeSpan.Zero, stock.GetProperty("updatedAt").GetDateTimeOffset().Offset);
    }

    private static void AssertPublic(JsonElement result, Guid variantId, int available, long version)
    {
        var variant = Assert.Single(result.GetProperty("variants").EnumerateArray());
        Assert.Equal(variantId, variant.GetProperty("variantId").GetGuid());
        Assert.Equal(available, variant.GetProperty("available").GetInt32());
        Assert.Equal(version, variant.GetProperty("stockVersion").GetInt64());
        Assert.False(variant.TryGetProperty("onHand", out _));
        Assert.False(variant.TryGetProperty("reserved", out _));
    }
}
