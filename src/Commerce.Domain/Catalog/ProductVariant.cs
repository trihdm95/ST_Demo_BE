using System.Text.Json;

namespace Commerce.Domain.Catalog;

public sealed class ProductVariant
{
    private ProductVariant() { }

    public ProductVariant(Guid productId, string sku, string name, decimal price, JsonElement attributes, bool isActive,
        DateTimeOffset createdAt)
    {
        Id = Guid.NewGuid();
        ProductId = productId;
        CreatedAt = createdAt;
        Update(sku, name, price, attributes, isActive);
    }

    public Guid Id { get; private set; }
    public Guid ProductId { get; private set; }
    public string Sku { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public decimal Price { get; private set; }
    public JsonElement Attributes { get; private set; }
    public bool IsActive { get; private set; }
    public Guid Version { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Update(string sku, string name, decimal price, JsonElement attributes, bool isActive)
    {
        Sku = sku;
        Name = name;
        Price = price;
        Attributes = attributes.Clone();
        IsActive = isActive;
        Version = Guid.NewGuid();
    }

    public void Deactivate() => Update(Sku, Name, Price, Attributes, false);
}
