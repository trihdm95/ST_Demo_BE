namespace Commerce.Domain.Catalog;

public sealed class ProductImage
{
    private ProductImage() { }

    public ProductImage(Guid id, Guid productId, int width, int height, string altText, int position)
    {
        Id = id;
        ProductId = productId;
        Width = width;
        Height = height;
        Update(altText, position);
    }

    public Guid Id { get; private set; }
    public Guid ProductId { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Position { get; private set; }
    public string AltText { get; private set; } = null!;

    public void Update(string altText, int position)
    {
        AltText = altText;
        Position = position;
    }
}
