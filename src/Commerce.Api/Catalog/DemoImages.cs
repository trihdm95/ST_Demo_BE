using Commerce.Domain.Catalog;
using Commerce.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Api.Catalog;

internal static class DemoImages
{
    public static async Task SeedAsync(CommerceDbContext database, ImageStorage storage, IHostEnvironment environment, bool enabled)
    {
        if (!enabled || !(environment.IsDevelopment() || environment.IsEnvironment("Demo"))) return;
        foreach (var sample in new[] { (101, 101), (102, 102), (103, 103), (104, 104), (106, 101) })
        {
            var productId = Guid.Parse($"9452a60a-8b2e-46e9-b166-{sample.Item1:D12}");
            var imageId = Guid.Parse($"cb66f9d2-932e-4e20-9af8-{sample.Item1:D12}");
            var product = await database.Products.SingleOrDefaultAsync(row => row.Id == productId);
            if (product is null || await database.ProductImages.AnyAsync(row => row.ProductId == productId)) continue;

            // A prior attempt may already have written the deterministic asset before its database transaction completed.
            var target = storage.PathFor(imageId);
            if (File.Exists(target)) File.Delete(target);
            await using var source = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "DemoImages", $"{sample.Item2}.webp"));
            var size = storage.Write(imageId, source) ?? throw new InvalidDataException("Invalid bundled fashion image.");
            database.ProductImages.Add(new ProductImage(imageId, productId, size.Width, size.Height, product.Name, 0));
            product.Touch();
            await database.SaveChangesAsync();
        }
    }
}
