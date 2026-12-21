using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Infrastructure.Catalog;

public static class CatalogDemoData
{
    private static readonly DateTimeOffset StartDate = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly (int Id, string Name, string Slug)[] Categories =
    [
        (1, "Dresses", "dresses"), (2, "Tops", "tops"), (3, "Trousers", "trousers"), (4, "Accessories", "accessories")
    ];

    private static readonly Sample[] Products =
    [
        new(101, 1, "Harbor Linen Midi", "A sleeveless midi with a relaxed waist and side pockets.",
            "Linen", "Meridian", "Minimal", "Daywear", true, 74m, [("Navy", "S", 100), ("Sand", "M", 4)]),
        new(102, 2, "Field Rib Crewneck", "A fitted crewneck with a soft rib texture.",
            "Cotton", "Meridian", "Casual", "Everyday", true, 29.50m, [("Ivory", "M", 20), ("Olive", "L", 2)]),
        new(103, 3, "Studio Pleated Trousers", "High-rise trousers with front pleats and a straight leg.",
            "Wool blend", "Rowan", "Tailored", "Work", true, 92m, [("Charcoal", "30", 17), ("Charcoal", "32", 0)]),
        new(104, 4, "Ridge Leather Belt", "A slim belt with a brushed brass buckle.",
            "Leather", "Rowan", "Classic", "Everyday", true, 35m, [("Black", "M", 13), ("Tan", "L", 3)]),
        new(105, 1, "Evening Satin Slip", "A satin slip from the previous season.",
            "Viscose", "Meridian", "Classic", "Evening", false, 64m, [("Plum", "M", 0)]),
        new(106, 1, "Flash Sale Linen Midi", "A limited run with dedicated stock for the flash-sale demonstration.",
            "Linen", "Meridian", "Minimal", "Daywear", true, 49m, [("Navy", "M", 100)])
    ];

    public static async Task SeedAsync(CommerceDbContext database, string environment, bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (!enabled || (!environment.Equals("Development", StringComparison.OrdinalIgnoreCase)
            && !environment.Equals("Demo", StringComparison.OrdinalIgnoreCase))) return;

        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        foreach (var category in Categories)
        {
            await database.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO categories (id, name, slug, is_active, version, created_at)
                VALUES ({StableId(category.Id)}, {category.Name}, {category.Slug}, TRUE, {Guid.NewGuid()}, {StartDate})
                ON CONFLICT DO NOTHING
                """, cancellationToken);
        }

        foreach (var sample in Products)
        {
            await SeedProduct(database, sample, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task SeedProduct(CommerceDbContext database, Sample sample, CancellationToken cancellationToken)
    {
        var categoryId = StableId(sample.Category);
        var category = await database.Categories.FromSql($"SELECT * FROM categories WHERE id = {categoryId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (category is null || (sample.Active && !category.IsActive)) return;

        var productId = StableId(sample.Id);
        var productAttributes = JsonSerializer.Serialize(new { material = sample.Material, brand = sample.Brand, style = sample.Style, occasion = sample.Occasion });
        var createdAt = StartDate.AddDays(sample.Id - 100);
        await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO products (id, category_id, name, description, attributes, is_active, version, created_at)
            VALUES ({productId}, {categoryId}, {sample.Name}, {sample.Description}, CAST({productAttributes} AS jsonb),
                {sample.Active}, {Guid.NewGuid()}, {createdAt})
            ON CONFLICT (id) DO NOTHING
            """, cancellationToken);

        await database.Products.FromSql($"SELECT * FROM products WHERE id = {productId} FOR UPDATE")
            .AsNoTracking().SingleAsync(cancellationToken);
        var inserted = 0;
        for (var index = 0; index < sample.Options.Length; index++)
        {
            var (color, size, onHand) = sample.Options[index];
            var variantId = StableId(sample.Id * 10 + index);
            var attributes = JsonSerializer.Serialize(new { color, size });
            var sku = $"COMM-{sample.Id}-{index + 1}";
            var name = $"{color} / {size}";
            inserted += await database.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO product_variants (id, product_id, sku, name, price, attributes, is_active, version, created_at)
                VALUES ({variantId}, {productId}, {sku}, {name}, {sample.Price + 2 * index},
                    CAST({attributes} AS jsonb), {sample.Active}, {Guid.NewGuid()}, {createdAt})
                ON CONFLICT DO NOTHING
                """, cancellationToken);
            await database.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inventory (variant_id, on_hand, reserved, version, updated_at)
                SELECT id, {onHand}, 0, 1, clock_timestamp()
                FROM product_variants WHERE id = {variantId} AND product_id = {productId}
                ON CONFLICT (variant_id) DO UPDATE
                SET on_hand = EXCLUDED.on_hand, version = 1, updated_at = GREATEST(inventory.updated_at, EXCLUDED.updated_at),
                    admission_rebuild_required = true
                WHERE inventory.version = 0 AND inventory.on_hand = 0 AND inventory.reserved = 0
                """, cancellationToken);
        }

        if (inserted > 0)
        {
            await database.Database.ExecuteSqlInterpolatedAsync($"UPDATE products SET version = {Guid.NewGuid()} WHERE id = {productId}",
                cancellationToken);
        }
    }

    private static Guid StableId(int id) => Guid.Parse($"9452a60a-8b2e-46e9-b166-{id:D12}");

    private sealed record Sample(int Id, int Category, string Name, string Description, string Material, string Brand,
        string Style, string Occasion, bool Active, decimal Price, (string Color, string Size, int OnHand)[] Options);
}
