using Commerce.Domain.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Infrastructure.Catalog;

internal static class CatalogMapping
{
    public const string UniqueCategorySlug = "ux_categories_slug";
    public const string UniqueSku = "ux_product_variants_sku";

    public static void Configure(ModelBuilder modelBuilder)
    {
        var category = modelBuilder.Entity<Category>();
        category.ToTable("categories", table =>
        {
            table.HasCheckConstraint("ck_categories_name", "btrim(name) <> ''");
            table.HasCheckConstraint("ck_categories_slug", "slug COLLATE \"C\" ~ '^[a-z0-9]([a-z0-9-]{0,62}[a-z0-9])?$'");
        });
        category.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        category.Property(row => row.Name).HasColumnName("name").HasMaxLength(160);
        category.Property(row => row.Slug).HasColumnName("slug").HasMaxLength(64);
        category.Property(row => row.IsActive).HasColumnName("is_active");
        category.Property(row => row.Version).HasColumnName("version").IsConcurrencyToken();
        category.Property(row => row.CreatedAt).HasColumnName("created_at");
        category.HasIndex(row => row.Slug).IsUnique().HasDatabaseName(UniqueCategorySlug);

        var product = modelBuilder.Entity<Product>();
        product.ToTable("products", table =>
        {
            table.HasCheckConstraint("ck_products_name", "btrim(name) <> ''");
            table.HasCheckConstraint("ck_products_description", "btrim(description) <> ''");
            table.HasCheckConstraint("ck_products_attributes", "jsonb_typeof(attributes) = 'object'");
        });
        product.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        product.Property(row => row.CategoryId).HasColumnName("category_id");
        product.Property(row => row.Name).HasColumnName("name").HasMaxLength(160);
        product.Property(row => row.Description).HasColumnName("description").HasMaxLength(2000);
        product.Property(row => row.Attributes).HasColumnName("attributes").HasColumnType("jsonb");
        product.Property(row => row.IsActive).HasColumnName("is_active");
        product.Property(row => row.Version).HasColumnName("version").IsConcurrencyToken();
        product.Property(row => row.CreatedAt).HasColumnName("created_at");
        product.HasOne(row => row.Category).WithMany().HasForeignKey(row => row.CategoryId).OnDelete(DeleteBehavior.Restrict);
        product.HasIndex(row => new { row.CategoryId, row.IsActive });
        product.HasIndex(row => new { row.IsActive, row.CreatedAt, row.Id }).IsDescending(false, true, false);
        product.HasIndex(row => row.Attributes).HasMethod("gin").HasOperators("jsonb_path_ops");

        var variant = modelBuilder.Entity<ProductVariant>();
        variant.ToTable("product_variants", table =>
        {
            table.HasCheckConstraint("ck_product_variants_name", "btrim(name) <> ''");
            table.HasCheckConstraint("ck_product_variants_sku", "sku COLLATE \"C\" ~ '^[A-Z0-9][A-Z0-9._-]{0,63}$'");
            table.HasCheckConstraint("ck_product_variants_price", "price BETWEEN 0.01 AND 9999999999.99");
            table.HasCheckConstraint("ck_product_variants_attributes", "jsonb_typeof(attributes) = 'object'");
        });
        variant.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        variant.Property(row => row.ProductId).HasColumnName("product_id");
        variant.Property(row => row.Sku).HasColumnName("sku").HasMaxLength(64);
        variant.Property(row => row.Name).HasColumnName("name").HasMaxLength(160);
        variant.Property(row => row.Price).HasColumnName("price").HasPrecision(12, 2);
        variant.Property(row => row.Attributes).HasColumnName("attributes").HasColumnType("jsonb");
        variant.Property(row => row.IsActive).HasColumnName("is_active");
        variant.Property(row => row.Version).HasColumnName("version").IsConcurrencyToken();
        variant.Property(row => row.CreatedAt).HasColumnName("created_at");
        variant.HasOne<Product>().WithMany(row => row.Variants).HasForeignKey(row => row.ProductId).OnDelete(DeleteBehavior.Restrict);
        variant.HasIndex(row => row.Sku).IsUnique().HasDatabaseName(UniqueSku);
        variant.HasIndex(row => new { row.ProductId, row.IsActive, row.Price });

        var image = modelBuilder.Entity<ProductImage>();
        image.ToTable("product_images", table =>
            table.HasCheckConstraint("ck_product_images_dimensions", "width > 0 AND height > 0 AND position >= 0"));
        image.HasKey(row => row.Id);
        image.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        image.Property(row => row.ProductId).HasColumnName("product_id");
        image.Property(row => row.Width).HasColumnName("width");
        image.Property(row => row.Height).HasColumnName("height");
        image.Property(row => row.Position).HasColumnName("position");
        image.Property(row => row.AltText).HasColumnName("alt_text").HasMaxLength(160);
        image.HasOne<Product>().WithMany(row => row.Images).HasForeignKey(row => row.ProductId).OnDelete(DeleteBehavior.Restrict);
        image.HasIndex(row => new { row.ProductId, row.Position });
    }
}
