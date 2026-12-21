using Commerce.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class CatalogSeedTests(AuthDatabaseFixture fixture)
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Demo")]
    public async Task SeedIsDeterministicAndDoesNotOverwriteExistingCatalogChanges(string environment)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await database.Database.MigrateAsync();
        await CatalogDemoData.SeedAsync(database, environment, true);

        var categories = await database.Categories.AsNoTracking().OrderBy(row => row.Slug).ToListAsync();
        Assert.Equal(new[] { "accessories", "dresses", "tops", "trousers" }, categories.Select(row => row.Slug));
        var products = await database.Products.AsNoTracking().OrderBy(row => row.Id).ToListAsync();
        var variants = await database.ProductVariants.AsNoTracking().OrderBy(row => row.Id).ToListAsync();
        Assert.Contains(products, row => row.IsActive);
        Assert.Contains(products, row => !row.IsActive);
        Assert.Contains(variants, row => row.Attributes.TryGetProperty("color", out _));
        Assert.Contains(variants, row => row.Attributes.TryGetProperty("size", out _));
        Assert.True(variants.Select(row => row.Price).Distinct().Count() > 1);

        var edit = products[0];
        await database.Products.Where(row => row.Id == edit.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Name, "Edited by admin"));
        var category = categories[0];
        await database.Categories.Where(row => row.Id == category.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Slug, "renamed-accessories"));
        var variant = variants[0];
        await database.ProductVariants.Where(row => row.Id == variant.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Sku, "RENAMED-SKU"));
        await CatalogDemoData.SeedAsync(database, environment, true);

        Assert.Equal(products.Select(row => row.Id), await database.Products.OrderBy(row => row.Id).Select(row => row.Id).ToListAsync());
        Assert.Equal(variants.Select(row => row.Id), await database.ProductVariants.OrderBy(row => row.Id).Select(row => row.Id).ToListAsync());
        Assert.Equal(4, await database.Categories.CountAsync());
        Assert.Equal("Edited by admin", (await database.Products.AsNoTracking().SingleAsync(row => row.Id == edit.Id)).Name);
        Assert.Equal("renamed-accessories", (await database.Categories.AsNoTracking().SingleAsync(row => row.Id == category.Id)).Slug);
        Assert.Equal("RENAMED-SKU", (await database.ProductVariants.AsNoTracking().SingleAsync(row => row.Id == variant.Id)).Sku);
    }

    [Theory]
    [InlineData("Production", true)]
    [InlineData("Development", false)]
    [InlineData("Demo", false)]
    public async Task SeedRequiresApprovedEnvironmentAndExplicitFlag(string environment, bool enabled)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await database.Database.MigrateAsync();
        await CatalogDemoData.SeedAsync(database, environment, enabled);
        Assert.False(await database.Categories.AnyAsync());
        Assert.False(await database.Products.AnyAsync());
    }
}
