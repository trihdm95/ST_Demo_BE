using System.Text.Json;

namespace Commerce.Domain.Catalog;

public sealed class Product
{
    private Product() { }

    public Product(Guid categoryId, string name, string description, JsonElement attributes, bool isActive, DateTimeOffset createdAt)
    {
        Id = Guid.NewGuid();
        CreatedAt = createdAt;
        Update(categoryId, name, description, attributes, isActive);
    }

    public Guid Id { get; private set; }
    public Guid CategoryId { get; private set; }
    public Category Category { get; private set; } = null!;
    public ICollection<ProductVariant> Variants { get; } = new List<ProductVariant>();
    public ICollection<ProductImage> Images { get; } = new List<ProductImage>();
    public string Name { get; private set; } = null!;
    public string Description { get; private set; } = null!;
    public JsonElement Attributes { get; private set; }
    public bool IsActive { get; private set; }
    public Guid Version { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Update(Guid categoryId, string name, string description, JsonElement attributes, bool isActive)
    {
        CategoryId = categoryId;
        Name = name;
        Description = description;
        Attributes = attributes.Clone();
        IsActive = isActive;
        Touch();
    }

    public void Deactivate()
    {
        IsActive = false;
        Touch();
    }

    public void Touch() => Version = Guid.NewGuid();
}
