using Commerce.Application.Catalog;

namespace Commerce.UnitTests;

public sealed class CatalogPagingTests
{
    [Theory]
    [InlineData(0, 20)]
    [InlineData(1, 0)]
    [InlineData(1, 31)]
    [InlineData(int.MaxValue, 30)]
    public void RejectsInvalidOrOverflowingPage(int page, int size) => Assert.Null(CatalogPage.Create(page, size, 30));

    [Fact]
    public void UsesBoundedDefaultsAndCalculatesOffset()
    {
        Assert.Equal(new CatalogPage(1, 10, 0), CatalogPage.Create(null, null, 10));
        Assert.Equal(new CatalogPage(2, 5, 5), CatalogPage.Create(2, 5, 10));
    }
}
