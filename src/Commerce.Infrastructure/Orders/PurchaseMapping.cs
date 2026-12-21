using Commerce.Domain.Catalog;
using Commerce.Domain.Inventory;
using Commerce.Domain.Orders;
using Commerce.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Commerce.Infrastructure.Orders;

internal static class PurchaseMapping
{
    internal const string UniqueCustomerKey = "ux_orders_customer_key";

    public static void Configure(ModelBuilder modelBuilder)
    {
        var order = modelBuilder.Entity<PurchaseOrder>();
        order.ToTable("orders", table =>
        {
            table.HasCheckConstraint("ck_orders_status", "status IN ('PendingPayment', 'Paid', 'Cancelled', 'Expired')");
            table.HasCheckConstraint("ck_orders_version", "version >= 0");
            table.HasCheckConstraint("ck_orders_deadline", "expires_at > created_at");
            table.HasCheckConstraint("ck_orders_idempotency_key", "idempotency_key COLLATE \"C\" ~ '^[a-zA-Z0-9._-]{1,128}$'");
        });
        order.HasKey(row => row.Id);
        order.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        order.Property(row => row.CustomerId).HasColumnName("customer_id");
        order.Property(row => row.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(PurchaseOrder.MaximumKeyLength).UseCollation("C");
        order.Property(row => row.Status).HasColumnName("status").HasMaxLength(16);
        order.Property(row => row.Version).HasColumnName("version").IsConcurrencyToken();
        order.Property(row => row.CreatedAt).HasColumnName("created_at");
        order.Property(row => row.ExpiresAt).HasColumnName("expires_at");
        order.Property(row => row.PaymentStatus).HasColumnName("payment_status").HasMaxLength(32).HasDefaultValue("Pending");
        order.Property(row => row.ShippingStatus).HasColumnName("shipping_status").HasMaxLength(16).HasDefaultValue("NotRequested");
        order.Property(row => row.NotificationStatus).HasColumnName("notification_status").HasMaxLength(16).HasDefaultValue("NotRequested");
        order.Property(row => row.ShipmentReference).HasColumnName("shipment_reference").HasMaxLength(48);
        order.HasOne<UserAccount>().WithMany().HasForeignKey(row => row.CustomerId).OnDelete(DeleteBehavior.Restrict);
        order.HasIndex(row => new { row.CustomerId, row.IdempotencyKey }).IsUnique().HasDatabaseName(UniqueCustomerKey);
        order.HasIndex(row => new { row.ExpiresAt, row.Id }).HasFilter("status = 'PendingPayment'");
        order.HasIndex(row => new { row.CustomerId, row.CreatedAt, row.Id }).IsDescending(false, true, false);

        var processed = modelBuilder.Entity<ProcessedOrderMessage>();
        processed.ToTable("processed_messages");
        processed.HasKey(row => new { row.Consumer, row.MessageId });
        processed.Property(row => row.Consumer).HasColumnName("consumer").HasMaxLength(64);
        processed.Property(row => row.MessageId).HasColumnName("message_id");
        processed.Property(row => row.ProcessedAt).HasColumnName("processed_at");

        var item = modelBuilder.Entity<OrderItem>();
        item.ToTable("order_items", table =>
        {
            table.HasCheckConstraint("ck_order_items_quantity", "quantity BETWEEN 1 AND 100");
            table.HasCheckConstraint("ck_order_items_price", "unit_price BETWEEN 0.01 AND 9999999999.99");
            table.HasCheckConstraint("ck_order_items_total", "total = unit_price * quantity");
            table.HasCheckConstraint("ck_order_items_currency", "currency = 'USD'");
        });
        item.HasKey(row => row.OrderId);
        item.Property(row => row.OrderId).HasColumnName("order_id").ValueGeneratedNever();
        item.Property(row => row.ProductId).HasColumnName("product_id");
        item.Property(row => row.VariantId).HasColumnName("variant_id");
        item.Property(row => row.ProductName).HasColumnName("product_name").HasMaxLength(160);
        item.Property(row => row.Description).HasColumnName("description").HasMaxLength(2000);
        item.Property(row => row.Sku).HasColumnName("sku").HasMaxLength(64);
        item.Property(row => row.UnitPrice).HasColumnName("unit_price").HasPrecision(12, 2);
        item.Property(row => row.Currency).HasColumnName("currency").HasMaxLength(3);
        item.Property(row => row.Quantity).HasColumnName("quantity");
        item.Property(row => row.Total).HasColumnName("total").HasPrecision(14, 2);
        item.HasOne<PurchaseOrder>().WithOne(row => row.Item).HasForeignKey<OrderItem>(row => row.OrderId).OnDelete(DeleteBehavior.Restrict);
        item.HasOne<Product>().WithMany().HasForeignKey(row => row.ProductId).OnDelete(DeleteBehavior.Restrict);
        item.HasOne<ProductVariant>().WithMany().HasForeignKey(row => row.VariantId).OnDelete(DeleteBehavior.Restrict);

        var reservation = modelBuilder.Entity<InventoryReservation>();
        reservation.ToTable("inventory_reservations", table =>
            table.HasCheckConstraint("ck_inventory_reservations_state", "state IN ('Active', 'Confirmed', 'Released')"));
        reservation.HasKey(row => row.OrderId);
        reservation.Property(row => row.OrderId).HasColumnName("order_id").ValueGeneratedNever();
        reservation.Property(row => row.VariantId).HasColumnName("variant_id");
        reservation.Property(row => row.State).HasColumnName("state").HasMaxLength(10);
        reservation.HasOne<PurchaseOrder>().WithOne(row => row.Reservation).HasForeignKey<InventoryReservation>(row => row.OrderId)
            .OnDelete(DeleteBehavior.Restrict);
        reservation.HasOne<OrderItem>().WithOne().HasForeignKey<InventoryReservation>(row => new { row.OrderId, row.VariantId })
            .HasPrincipalKey<OrderItem>(row => new { row.OrderId, row.VariantId }).OnDelete(DeleteBehavior.Restrict);
        reservation.HasOne<InventoryStock>().WithMany().HasForeignKey(row => row.VariantId).OnDelete(DeleteBehavior.Restrict);

        var outbox = modelBuilder.Entity<OutboxMessage>();
        outbox.ToTable("outbox_messages", table =>
            table.HasCheckConstraint("ck_outbox_messages_attempts", "attempts >= 0"));
        outbox.HasKey(row => row.Id);
        outbox.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        outbox.Property(row => row.Type).HasColumnName("type").HasMaxLength(80);
        outbox.Property(row => row.Payload).HasColumnName("payload").HasColumnType("jsonb");
        outbox.Property(row => row.CreatedAt).HasColumnName("created_at");
        outbox.Property(row => row.AvailableAt).HasColumnName("available_at");
        outbox.Property(row => row.PublishedAt).HasColumnName("published_at");
        outbox.Property(row => row.Attempts).HasColumnName("attempts");
        outbox.Property(row => row.TraceParent).HasColumnName("trace_parent");
        outbox.Property(row => row.TraceState).HasColumnName("trace_state");
        outbox.HasIndex(row => new { row.AvailableAt, row.Id }).HasFilter("published_at IS NULL");
    }
}
