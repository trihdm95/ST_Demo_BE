using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Commerce.IntegrationTests.CatalogTestHost;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class CatalogWriteTests(AuthDatabaseFixture fixture)
{
    [Fact]
    public async Task MigrationProtectsCategoryReferencesAndVariantPricesInPostgres()
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await database.Database.MigrateAsync();
        Assert.Contains(await database.Database.GetAppliedMigrationsAsync(), migration => migration.EndsWith("_ProductCatalog"));

        var notFound = await Assert.ThrowsAsync<PostgresException>(() => database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO products (id, category_id, name, description, attributes, is_active, version, created_at)
            VALUES ({Guid.NewGuid()}, {Guid.NewGuid()}, 'Invalid product', 'Description', jsonb_build_object(), true, {Guid.NewGuid()}, now())
            """));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, notFound.SqlState);

        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id);
        await using var connection = new NpgsqlConnection(host.DatabaseConnectionString);
        await connection.OpenAsync();
        await using var badPrice = new NpgsqlCommand("""
            INSERT INTO product_variants (id, product_id, sku, name, price, attributes, is_active, version, created_at)
            VALUES (@id, @product, 'BAD-PRICE', 'Variant', CAST(@price AS numeric), '{}', true, @version, now())
            """, connection);
        badPrice.Parameters.AddWithValue("id", Guid.NewGuid());
        badPrice.Parameters.AddWithValue("product", product.Id);
        badPrice.Parameters.AddWithValue("version", Guid.NewGuid());
        var price = badPrice.Parameters.AddWithValue("price", "0");
        foreach (var value in new[] { "0", "NaN" })
        {
            price.Value = value;
            var invalid = await Assert.ThrowsAsync<PostgresException>(() => badPrice.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalid.SqlState);
        }
    }

    [Fact]
    public async Task CategoryCrudEnforcesSlugAndActiveProductConstraints()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin, "Dresses", " DRESSES ");
        var path = $"{Categories}/{category.Id}";
        Assert.Equal("dresses", category.Body.GetProperty("slug").GetString());
        Assert.NotNull(category.ETag);
        Assert.Equal(category.ETag, (await Read(await admin.GetAsync(path))).ETag);
        await Problem(await admin.PostAsJsonAsync(Categories, new { name = "Other", slug = "dresses", isActive = true }),
            HttpStatusCode.Conflict, "duplicate_category_slug");
        await Problem(await admin.PostAsJsonAsync(Categories, new { name = " ", slug = "bad slug" }),
            HttpStatusCode.BadRequest, "validation_failed");

        var renamed = await Read(await Update(admin, path, new { name = "Day Dresses", slug = "day-dresses", isActive = true }, category.ETag));
        Assert.NotEqual(category.ETag, renamed.ETag);
        Assert.Equal("Day Dresses", renamed.Body.GetProperty("name").GetString());
        await CreateProduct(admin, category.Id);
        await Problem(await Delete(admin, path, renamed.ETag), HttpStatusCode.Conflict, "category_in_use");

        var empty = await CreateCategory(admin, "Tops", "tops");
        using var deactivated = await Delete(admin, $"{Categories}/{empty.Id}", empty.ETag);
        Assert.Equal(HttpStatusCode.NoContent, deactivated.StatusCode);
        Assert.False((await Read(await admin.GetAsync($"{Categories}/{empty.Id}"))).Body.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task ProductCrudPersistsAttributesAndChecksVersionsAndVisibility()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        using var anonymous = host.CreateClient();
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id, attributes: new { material = "Linen", lined = true, weight_g = 180 });
        var path = $"{Products}/{product.Id}";
        var detail = await Read(await anonymous.GetAsync($"{PublicCatalog}/products/{product.Id}"));
        var attributes = detail.Body.GetProperty("attributes");
        Assert.Equal("Linen", attributes.GetProperty("material").GetString());
        Assert.True(attributes.GetProperty("lined").GetBoolean());
        Assert.Equal(180, attributes.GetProperty("weight_g").GetInt32());
        Assert.False(detail.Body.TryGetProperty("version", out _));

        await Problem(await Update(admin, path, ProductBody(category.Id, "New name"), null),
            (HttpStatusCode)428, "precondition_required");
        var updated = await Read(await Update(admin, path, ProductBody(category.Id, "New name"), product.ETag));
        Assert.Equal("New name", updated.Body.GetProperty("name").GetString());
        await Problem(await Delete(admin, path, product.ETag), HttpStatusCode.PreconditionFailed, "version_conflict");
        using var deleted = await Delete(admin, path, updated.ETag);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var invisible = await anonymous.GetAsync($"{PublicCatalog}/products/{product.Id}");
        Assert.Equal(HttpStatusCode.NotFound, invisible.StatusCode);
        Assert.False((await Read(await admin.GetAsync(path))).Body.GetProperty("isActive").GetBoolean());
        var reactivated = await Read(await Update(admin, path, ProductBody(category.Id, "New name"), deleted.Headers.ETag?.ToString()));
        Assert.True(reactivated.Body.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task ProductValidationRejectsUnknownOrInactiveCategoryAndInvalidAttributes()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        await Problem(await admin.PostAsJsonAsync(Products, ProductBody(Guid.NewGuid(), "Unknown category")),
            HttpStatusCode.BadRequest, "validation_failed");
        var category = await CreateCategory(admin);
        await Problem(await admin.PostAsJsonAsync(Products, ProductBody(category.Id, new string('x', 161))),
            HttpStatusCode.BadRequest, "validation_failed");
        await Problem(await admin.PostAsJsonAsync(Products, ProductBody(category.Id, "Invalid attributes", attributes: new { material = new[] { "Linen" } })),
            HttpStatusCode.BadRequest, "validation_failed");
        using var deactivated = await Delete(admin, $"{Categories}/{category.Id}", category.ETag);
        deactivated.EnsureSuccessStatusCode();
        await Problem(await admin.PostAsJsonAsync(Products, ProductBody(category.Id, "Inactive category")),
            HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task InvalidUnicodeInJsonbAttributesIsAValidationError()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin);
        var body = $$"""
            {"categoryId":"{{category.Id}}","name":"Broken attribute","description":"Test","isActive":true,
             "attributes":{"material":"\uD800"}
            }
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        await Problem(await admin.PostAsync(Products, content), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task CategoryDeactivationCannotRaceAProductIntoAnInactiveCategory()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin);
        var disable = Delete(admin, $"{Categories}/{category.Id}", category.ETag);
        var create = admin.PostAsJsonAsync(Products, ProductBody(category.Id, "Competing product"));
        await Task.WhenAll(disable, create);
        using var disabled = await disable;
        using var created = await create;
        if (disabled.StatusCode == HttpStatusCode.NoContent)
        {
            Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
    }

    [Fact]
    public async Task VariantCrudUpdatesAggregateVersionAndRetainsInactiveSku()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id);
        var uri = $"{Products}/{product.Id}/variants";
        var variant = await Read(await admin.PostAsJsonAsync(uri, VariantBody(" dr-1 ")), HttpStatusCode.Created);
        Assert.Equal("DR-1", variant.Body.GetProperty("sku").GetString());
        Assert.NotEqual(product.ETag, (await Read(await admin.GetAsync($"{Products}/{product.Id}"))).ETag);

        var saved = await Read(await Update(admin, $"{uri}/{variant.Id}", VariantBody("DR-1", 55.50m), variant.ETag));
        Assert.Equal(55.50m, saved.Body.GetProperty("price").GetDecimal());
        Assert.Equal("M", saved.Body.GetProperty("attributes").GetProperty("size").GetString());
        await Problem(await Update(admin, $"{uri}/{variant.Id}", VariantBody("DR-1"), variant.ETag),
            HttpStatusCode.PreconditionFailed, "version_conflict");
        using var deleted = await Delete(admin, $"{uri}/{variant.Id}", saved.ETag);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var detail = await Read(await admin.GetAsync($"{PublicCatalog}/products/{product.Id}"));
        Assert.Empty(detail.Body.GetProperty("variants").EnumerateArray());
        await Problem(await admin.PostAsJsonAsync(uri, VariantBody("dr-1")), HttpStatusCode.Conflict, "duplicate_sku");
        await Problem(await admin.PostAsJsonAsync(uri, VariantBody("DR-2", 1.234m)), HttpStatusCode.BadRequest, "validation_failed");
        await Problem(await admin.PostAsJsonAsync(uri, VariantBody("DR-2", attributes: new { size = new { unit = "M" } })),
            HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task ConcurrentSkuCreationCommitsOneVariantAndRollsBackLosingParentVersion()
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin);
        var first = await CreateProduct(admin, category.Id, "First");
        var second = await CreateProduct(admin, category.Id, "Second");
        var products = new[] { first, second };

        var responses = await Task.WhenAll(products.Select(product =>
            admin.PostAsJsonAsync($"{Products}/{product.Id}/variants", VariantBody("racing-sku"))));
        try
        {
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            var loser = products[Array.FindIndex(responses, response => response.StatusCode == HttpStatusCode.Conflict)];
            var detail = await Read(await admin.GetAsync($"{Products}/{loser.Id}"));
            Assert.Equal(loser.ETag, detail.ETag);
            Assert.Empty(detail.Body.GetProperty("variants").EnumerateArray());
            var problem = await responses.Single(response => response.StatusCode == HttpStatusCode.Conflict).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("duplicate_sku", problem.GetProperty("code").GetString());
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentChangesSharingAnEtagCannotBothCommit(bool deactivate)
    {
        await using var host = await StartAsync(fixture);
        using var admin = await host.SignInAsync();
        var category = await CreateCategory(admin);
        var product = await CreateProduct(admin, category.Id);
        var url = $"{Products}/{product.Id}";
        var first = Update(admin, url, ProductBody(category.Id, "First edit"), product.ETag);
        var second = deactivate ? Delete(admin, url, product.ETag) : Update(admin, url, ProductBody(category.Id, "Second edit"), product.ETag);
        var responses = await Task.WhenAll(first, second);
        try
        {
            Assert.Single(responses, response => response.IsSuccessStatusCode);
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.PreconditionFailed);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task ManagementRoutesRequireAdminWhilePublicBrowserAllowsEveryone()
    {
        await using var host = await StartAsync(fixture);
        using var anonymous = host.CreateClient();
        using var customer = await host.SignInAsync("user1");
        using var admin = await host.SignInAsync();
        foreach (var browse in new[] { anonymous, customer })
        {
            using var publicCategories = await browse.GetAsync($"{PublicCatalog}/categories");
            Assert.Equal(HttpStatusCode.OK, publicCategories.StatusCode);
            var expected = browse == anonymous ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            using var denied = await browse.PostAsJsonAsync(Categories, new { name = "Tops", slug = "tops" });
            Assert.Equal(expected, denied.StatusCode);
            using var products = await browse.GetAsync($"{Products}/{Guid.NewGuid()}");
            Assert.Equal(expected, products.StatusCode);
            using var variants = await browse.PostAsJsonAsync($"{Products}/{Guid.NewGuid()}/variants", VariantBody("DR-1"));
            Assert.Equal(expected, variants.StatusCode);
        }
        await CreateCategory(admin);
    }
}
