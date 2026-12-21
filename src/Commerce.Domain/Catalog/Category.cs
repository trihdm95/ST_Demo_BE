namespace Commerce.Domain.Catalog;

public sealed class Category
{
    private Category() { }

    public Category(string name, string slug, bool isActive, DateTimeOffset createdAt)
    {
        Id = Guid.NewGuid();
        CreatedAt = createdAt;
        Update(name, slug, isActive);
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public string Slug { get; private set; } = null!;
    public bool IsActive { get; private set; }
    public Guid Version { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Update(string name, string slug, bool isActive)
    {
        Name = name;
        Slug = slug;
        IsActive = isActive;
        Version = Guid.NewGuid();
    }

    public void Deactivate() => Update(Name, Slug, false);
}
