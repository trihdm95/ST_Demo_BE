using Commerce.Domain.Catalog;
using Commerce.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Commerce.IntegrationTests;

[Collection(AuthDatabaseCollection.Name)]
public sealed class InventoryInitializationTests(AuthDatabaseFixture fixture)
{
    [Fact]
    public async Task MigrationBackfillsExistingVariantsAndProtectsStockWithDatabaseConstraints()
    {
        await using var database = await fixture.CreateDatabaseAsync();
        var previous = database.Database.GetMigrations().Single(name => name.EndsWith("_ProductCatalog"));
        await database.GetService<IMigrator>().MigrateAsync(previous);
        var now = DateTimeOffset.UnixEpoch;
        var category = new Category("Test category", "test-category", true, now);
        var product = new Product(category.Id, "Test product", "Test description", CatalogRules.EmptyAttributes, true, now);
        var variant = new ProductVariant(product.Id, "OLD-VARIANT", "Small", 12m, CatalogRules.EmptyAttributes, true, now);
        database.AddRange(category, product, variant);
        await database.SaveChangesAsync();

        await database.Database.MigrateAsync();
        Assert.Contains(await database.Database.GetAppliedMigrationsAsync(), name => name.EndsWith("_VariantInventory"));
        Assert.Equal(0, await database.Database.SqlQuery<int>($"SELECT on_hand AS \"Value\" FROM inventory WHERE variant_id = {variant.Id}").SingleAsync());

        foreach (var (onHand, reserved) in new[] { (-1, 0), (1, -1), (1, 2) })
        {
            await Reject(database.Database.ExecuteSqlInterpolatedAsync($"UPDATE inventory SET on_hand = {onHand}, reserved = {reserved} WHERE variant_id = {variant.Id}"),
                PostgresErrorCodes.CheckViolation);
        }

        await Reject(database.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO inventory (variant_id, on_hand, reserved, version, updated_at) VALUES ({variant.Id}, 0, 0, 0, {now})"),
            PostgresErrorCodes.UniqueViolation);
        await Reject(database.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO inventory (variant_id, on_hand, reserved, version, updated_at) VALUES ({Guid.NewGuid()}, 0, 0, 0, {now})"),
            PostgresErrorCodes.ForeignKeyViolation);
        await Reject(database.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM product_variants WHERE id = {variant.Id}"),
            PostgresErrorCodes.ForeignKeyViolation);

        await database.Database.ExecuteSqlInterpolatedAsync($"UPDATE inventory SET on_hand = 7, version = 1 WHERE variant_id = {variant.Id}");
        await database.Database.MigrateAsync();
        Assert.Equal(7, await database.Database.SqlQuery<int>($"SELECT on_hand AS \"Value\" FROM inventory WHERE variant_id = {variant.Id}").SingleAsync());
    }

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Demo", true)]
    [InlineData("Production", false)]
    public async Task CatalogSeedInitializesOnlyOptedInStockAndPreservesAdministratorChanges(string environment, bool expectSamples)
    {
        await using var database = await fixture.CreateDatabaseAsync();
        await database.Database.MigrateAsync();
        await CatalogDemoData.SeedAsync(database, environment, enabled: true);
        var amounts = await database.Database.SqlQuery<int>($"SELECT on_hand AS \"Value\" FROM inventory").ToListAsync();
        if (!expectSamples)
        {
            Assert.Empty(amounts);
            return;
        }

        Assert.Equal(10, amounts.Count);
        Assert.Contains(0, amounts);
        Assert.Contains(amounts, amount => amount is > 0 and < 5);
        Assert.Contains(100, amounts);
        Assert.Equal(0, await database.Database.SqlQuery<int>($"SELECT COALESCE(SUM(reserved), 0)::integer AS \"Value\" FROM inventory").SingleAsync());

        var variantId = await database.ProductVariants.Where(variant => variant.Sku == "COMM-101-1").Select(row => row.Id).SingleAsync();
        await database.Database.ExecuteSqlInterpolatedAsync($"UPDATE inventory SET on_hand = 0, version = version + 1 WHERE variant_id = {variantId}");
        await CatalogDemoData.SeedAsync(database, environment, enabled: true);
        Assert.Equal(0, await database.Database.SqlQuery<int>($"SELECT on_hand AS \"Value\" FROM inventory WHERE variant_id = {variantId}").SingleAsync());
        Assert.Equal(10, await database.Database.SqlQuery<int>($"SELECT on_hand AS \"Value\" FROM inventory").CountAsync());
        Assert.Equal(100, await database.Database.SqlQuery<int>($"""
            SELECT stock.on_hand AS "Value" FROM inventory stock JOIN product_variants variant ON variant.id = stock.variant_id
            WHERE variant.sku = 'COMM-106-1'
            """).SingleAsync());
    }

    private static async Task Reject(Task<int> write, string sqlState)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => write);
        Assert.Equal(sqlState, error.SqlState);
    }
}
