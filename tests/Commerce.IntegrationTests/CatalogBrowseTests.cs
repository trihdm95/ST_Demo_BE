using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class CatalogBrowseTests(AuthDatabaseFixture fixture)
{
    [Fact]
    public async Task SearchCategoryStatusAndPagingFilterOnTheServer()
    {
        await using var host = await StartAsync(fixture, maxPageSize: 3);
        using var admin = await host.SignInAsync();
        using var customer = await host.SignInAsync("user1");
        using var anonymous = host.CreateClient();
        var dresses = await CreateCategory(admin);
        var tops = await CreateCategory(admin, "Tops", "tops");
        var first = await CreateProduct(admin, dresses.Id, "Linen Midi");
        var second = await CreateProduct(admin, dresses.Id, "Linen Midi");
        var inactive = await CreateProduct(admin, dresses.Id, "Linen archive", false);
        var shirt = await CreateProduct(admin, tops.Id, "Cotton shirt");
        await AddVariant(admin, shirt.Id, "COTTON-100", 15);
        await AddVariant(admin, first.Id, "DRAFT-SKU", 10, active: false);

        var expected = new[] { first.Id, second.Id }.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).ToArray();
        var uri = $"{PublicCatalog}/products?q=LINEN&categoryId={dresses.Id}&sort=nameAsc&pageSize=1";
        var page1 = await Read(await anonymous.GetAsync(uri));
        var page2 = await Read(await customer.GetAsync(uri + "&page=2"));
        Assert.Equal(2, page1.Body.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, page1.Body.GetProperty("page").GetInt32());
        Assert.Equal(1, page1.Body.GetProperty("pageSize").GetInt32());
        Assert.Equal(expected.Take(1), Ids(page1));
        Assert.Equal(expected.Skip(1), Ids(page2));
        Assert.Empty(Ids(await Read(await anonymous.GetAsync(uri + "&page=3"))));
        Assert.Equal(new[] { shirt.Id }, Ids(await Read(await anonymous.GetAsync($"{PublicCatalog}/products?q=cotton-100"))));
        Assert.Empty(Ids(await Read(await anonymous.GetAsync($"{PublicCatalog}/products?q=DRAFT-SKU"))));
        Assert.Empty(Ids(await Read(await anonymous.GetAsync($"{PublicCatalog}/products?q=%25"))));
        Assert.Equal(new[] { inactive.Id }, Ids(await Read(await admin.GetAsync($"{Products}?isActive=false"))));
        using var denied = await customer.GetAsync(Products);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task PricesUseTheLowestActiveVariantAndSortMissingPricesLast()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        using var browse = host.CreateClient();
        var category = await CreateCategory(admin);
        var less = await CreateProduct(admin, category.Id, "Low price");
        var more = await CreateProduct(admin, category.Id, "High price");
        var missing = await CreateProduct(admin, category.Id, "No active price");
        await AddVariant(admin, less.Id, "L-1", 7);
        await AddVariant(admin, less.Id, "L-2", 91);
        await AddVariant(admin, more.Id, "H-1", 20);
        await AddVariant(admin, more.Id, "H-2", 1, active: false);
        await AddVariant(admin, missing.Id, "N-1", 2, active: false);

        var asc = await Read(await browse.GetAsync($"{PublicCatalog}/products?sort=priceAsc"));
        var desc = await Read(await browse.GetAsync($"{PublicCatalog}/products?sort=priceDesc"));
        Assert.Equal(new[] { less.Id, more.Id, missing.Id }, Ids(asc));
        Assert.Equal(new[] { more.Id, less.Id, missing.Id }, Ids(desc));
        Assert.Equal(7m, asc.Body.GetProperty("items")[0].GetProperty("priceFrom").GetDecimal());
    }

    [Fact]
    public async Task FiltersJsonbProductAndVariantAttributesAndRequiresTheSameActiveVariant()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        using var publicClient = host.CreateClient();
        var category = await CreateCategory(admin);
        var material = new { material = "Linen", brand = "Rivermill", style = "Classic", occasion = "Daywear" };
        var match = await CreateProduct(admin, category.Id, "Matching", attributes: material);
        var split = await CreateProduct(admin, category.Id, "Split variants", attributes: material);
        var different = await CreateProduct(admin, category.Id, "Different material", attributes: new { material = "Cotton" });
        await AddVariant(admin, match.Id, "MATCH", 10, attributes: new { color = "Navy", size = "M" });
        await AddVariant(admin, split.Id, "SPLIT-1", 12, attributes: new { color = "Navy", size = "S" });
        await AddVariant(admin, split.Id, "SPLIT-2", 14, attributes: new { color = "Ivory", size = "M" });
        await AddVariant(admin, split.Id, "SPLIT-3", 14, false, new { color = "Navy", size = "M" });
        await AddVariant(admin, different.Id, "OTHER", 16, attributes: new { color = "Navy", size = "M" });

        var response = await Read(await publicClient.GetAsync($"{PublicCatalog}/products?material=Linen&brand=Rivermill&style=Classic&occasion=Daywear&color=Navy&size=M"));
        Assert.Equal(new[] { match.Id }, Ids(response));
        Assert.Empty(Ids(await Read(await publicClient.GetAsync($"{PublicCatalog}/products?material=linen"))));
    }

    [Theory]
    [InlineData("sort=sku", "invalid_sort")]
    [InlineData("page=0", "validation_failed")]
    [InlineData("pageSize=4", "validation_failed")]
    [InlineData("pageSize=0", "validation_failed")]
    public async Task RejectsInvalidPagingOrSort(string query, string code)
    {
        await using var host = await StartAsync(fixture, maxPageSize: 3);
        using var client = host.CreateClient();
        await Problem(await client.GetAsync($"{PublicCatalog}/products?{query}"), HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task CategoryProductListAndDetailValidatorsRevalidateChangesWithoutRedis()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        using var browse = host.CreateClient();
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id);
        var variant = await AddVariant(admin, product.Id, "DR-LINEN", 12);
        var categoriesUrl = $"{PublicCatalog}/categories";
        var listUrl = $"{PublicCatalog}/products";
        var detailUrl = $"{listUrl}/{product.Id}";
        var categoriesTag = await VerifyNotModified(browse, categoriesUrl);
        var listTag = await VerifyNotModified(browse, listUrl);
        var detailTag = await VerifyNotModified(browse, detailUrl);

        await Read(await Update(admin, $"{Categories}/{category.Id}", new { name = "Day Dresses", slug = "dresses", isActive = true }, category.ETag));
        var categories = await Read(await Conditional(browse, categoriesUrl, categoriesTag));
        Assert.NotEqual(categoriesTag, categories.ETag);
        await Read(await Update(admin, $"{Products}/{product.Id}/variants/{variant.Id}", VariantBody("DR-LINEN", 22), variant.ETag));
        var newDetail = await Read(await Conditional(browse, detailUrl, detailTag));
        var newList = await Read(await Conditional(browse, listUrl, listTag));
        Assert.NotEqual(detailTag, newDetail.ETag);
        Assert.NotEqual(listTag, newList.ETag);
        Assert.Equal(22m, newDetail.Body.GetProperty("variants")[0].GetProperty("price").GetDecimal());
        Assert.Equal(22m, newList.Body.GetProperty("items")[0].GetProperty("priceFrom").GetDecimal());

        using var adminDetail = await admin.GetAsync($"{Products}/{product.Id}");
        Assert.True(adminDetail.Headers.CacheControl?.NoStore);
        using var deactivated = await Delete(admin, $"{Products}/{product.Id}", adminDetail.Headers.ETag?.ToString());
        Assert.Equal(HttpStatusCode.NoContent, deactivated.StatusCode);
        using var hidden = await Conditional(browse, detailUrl, newDetail.ETag!);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        var filtered = await Read(await Conditional(browse, listUrl, newList.ETag!));
        Assert.Empty(Ids(filtered));
    }

    [Fact]
    public async Task OpenApiDocumentsPublicFiltersAndAdminBearerSecurity()
    {
        await using var host = await StartAsync(fixture);
        using var publicClient = host.CreateClient();
        using var document = JsonDocument.Parse(await publicClient.GetStringAsync("/openapi/v1.json"));
        var routes = document.RootElement.GetProperty("paths");
        var browse = routes.GetProperty("/api/v1/products").GetProperty("get");
        Assert.Contains(browse.GetProperty("parameters").EnumerateArray(), parameter => parameter.GetProperty("name").GetString() == "material");
        Assert.True(!browse.TryGetProperty("security", out var security) || security.GetArrayLength() == 0);
        var admin = routes.GetProperty("/api/v1/admin/products").GetProperty("post");
        Assert.True(admin.GetProperty("security")[0].TryGetProperty("Bearer", out _));
        var update = routes.GetProperty("/api/v1/admin/products/{productId}").GetProperty("put");
        Assert.Contains(update.GetProperty("parameters").EnumerateArray(), parameter =>
            parameter.GetProperty("name").GetString() == "If-Match" && parameter.GetProperty("in").GetString() == "header");
        Assert.True(update.GetProperty("responses").TryGetProperty("412", out _));
    }

    private static Guid[] Ids(CatalogResponse response) =>
        response.Body.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();

    private static async Task<CatalogResponse> AddVariant(HttpClient client, Guid productId, string sku, decimal price,
        bool active = true, object? attributes = null) =>
        await Read(await client.PostAsJsonAsync($"{Products}/{productId}/variants", VariantBody(sku, price, active, attributes)), HttpStatusCode.Created);

    private static async Task<string> VerifyNotModified(HttpClient browser, string url)
    {
        using var first = await browser.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(15), first.Headers.CacheControl?.MaxAge);
        var tag = Assert.IsType<System.Net.Http.Headers.EntityTagHeaderValue>(first.Headers.ETag);
        using var unchanged = await Conditional(browser, url, tag.ToString());
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Equal(tag, unchanged.Headers.ETag);
        Assert.Empty(await unchanged.Content.ReadAsByteArrayAsync());
        return tag.ToString();
    }

    private static async Task<HttpResponseMessage> Conditional(HttpClient browser, string url, string tag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("If-None-Match", tag);
        return await browser.SendAsync(request);
    }
}
