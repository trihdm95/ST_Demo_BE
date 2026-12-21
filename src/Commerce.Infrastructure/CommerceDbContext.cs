using Commerce.Domain.Catalog;
using Commerce.Domain.Inventory;
using Commerce.Domain.Orders;
using Commerce.Domain.Users;
using Commerce.Infrastructure.Catalog;
using Commerce.Infrastructure.Inventory;
using Commerce.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Infrastructure;

public sealed class CommerceDbContext(DbContextOptions<CommerceDbContext> options) : DbContext(options)
{
    public DbSet<UserAccount> Users => Set<UserAccount>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<ProductImage> ProductImages => Set<ProductImage>();
    public DbSet<InventoryStock> Inventory => Set<InventoryStock>();
    public DbSet<PurchaseOrder> Orders => Set<PurchaseOrder>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var user = modelBuilder.Entity<UserAccount>();
        user.ToTable("user_accounts", table =>
        {
            table.HasCheckConstraint("ck_user_accounts_role", "role IN ('Admin', 'Customer')");
            table.HasCheckConstraint("ck_user_accounts_username", "username COLLATE \"C\" ~ '^[a-z0-9._-]{1,64}$'");
        });
        user.HasKey(account => account.Id);
        user.Property(account => account.Id).HasColumnName("id").ValueGeneratedNever();
        user.Property(account => account.Username).HasColumnName("username").HasMaxLength(64);
        user.HasIndex(account => account.Username).IsUnique();
        user.Property(account => account.PasswordHash).HasColumnName("password_hash");
        user.Property(account => account.Role).HasColumnName("role").HasConversion<string>().HasMaxLength(8);
        user.Property(account => account.IsActive).HasColumnName("is_active");
        user.Property(account => account.CreatedAt).HasColumnName("created_at");
        CatalogMapping.Configure(modelBuilder);
        InventoryMapping.Configure(modelBuilder);
        PurchaseMapping.Configure(modelBuilder);
    }
}
