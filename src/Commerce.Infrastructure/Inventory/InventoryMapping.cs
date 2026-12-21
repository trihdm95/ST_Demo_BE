using Commerce.Domain.Catalog;
using Commerce.Domain.Inventory;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Infrastructure.Inventory;

internal static class InventoryMapping
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        var stock = modelBuilder.Entity<InventoryStock>();
        stock.ToTable("inventory", table =>
        {
            table.HasCheckConstraint("ck_inventory_quantities", "on_hand >= 0 AND reserved >= 0 AND reserved <= on_hand");
            table.HasCheckConstraint("ck_inventory_version", "version >= 0");
        });
        stock.HasKey(row => row.VariantId);
        stock.Property(row => row.VariantId).HasColumnName("variant_id").ValueGeneratedNever();
        stock.Property(row => row.OnHand).HasColumnName("on_hand");
        stock.Property(row => row.Reserved).HasColumnName("reserved");
        stock.Property(row => row.Version).HasColumnName("version").IsConcurrencyToken();
        stock.Property(row => row.UpdatedAt).HasColumnName("updated_at");
        stock.Property(row => row.AdmissionGeneration).HasColumnName("admission_generation").HasDefaultValue(Guid.Empty);
        stock.Property(row => row.AdmissionRebuildRequired).HasColumnName("admission_rebuild_required").HasDefaultValue(true);
        stock.Ignore(row => row.Available);
        stock.HasOne<ProductVariant>().WithOne().HasForeignKey<InventoryStock>(row => row.VariantId).OnDelete(DeleteBehavior.Restrict);
    }
}
