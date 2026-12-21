namespace Commerce.Application.Catalog;

public sealed record CatalogPage(int Number, int Size, int Offset)
{
    public static CatalogPage? Create(int? page, int? pageSize, int maximumPageSize)
    {
        var number = page ?? 1;
        var size = pageSize ?? Math.Min(20, maximumPageSize);
        var offset = (number - 1L) * size;
        return number < 1 || size < 1 || size > maximumPageSize || offset > int.MaxValue
            ? null : new CatalogPage(number, size, (int)offset);
    }
}
