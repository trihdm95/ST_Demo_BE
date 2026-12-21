using System.Text.Json;
using Commerce.Domain.Catalog;

namespace Commerce.UnitTests;

public sealed class CatalogRulesTests
{
    [Fact]
    public void ProductCreationAndActivationTransitionsKeepIdentityAndChangeVersion()
    {
        var category = Guid.NewGuid();
        var attributes = JsonSerializer.SerializeToElement(new { material = "Linen" });
        var created = DateTimeOffset.UnixEpoch;
        var product = new Product(category, "Linen shirt", "Summer shirt", attributes, true, created);
        var id = product.Id;
        var version = product.Version;
        Assert.True(product.IsActive);
        Assert.Equal(category, product.CategoryId);
        Assert.Equal(created, product.CreatedAt);
        Assert.Equal("Linen", product.Attributes.GetProperty("material").GetString());

        product.Deactivate();
        Assert.False(product.IsActive);
        Assert.NotEqual(version, product.Version);
        var deactivated = product.Version;
        product.Update(category, "Linen shirt", "Summer shirt", attributes, true);
        Assert.True(product.IsActive);
        Assert.Equal(id, product.Id);
        Assert.NotEqual(deactivated, product.Version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Dre\0ss")]
    public void RejectsInvalidCatalogNames(string input) => Assert.False(CatalogRules.IsNameValid(input));

    [Fact]
    public void LimitsCatalogNameLength() => Assert.False(CatalogRules.IsNameValid(new string('a', 161)));

    [Theory]
    [InlineData("  Dresses-2 ", "dresses-2")]
    [InlineData("-dresses", null)]
    [InlineData("dresses / tops", null)]
    public void ValidatesAndNormalizesCategorySlug(string input, string? expected) =>
        Assert.Equal(expected, CatalogRules.NormalizeSlug(input));

    [Theory]
    [InlineData(" dr-s.01_a ", "DR-S.01_A")]
    [InlineData("sku/1", null)]
    [InlineData("-extra", null)]
    [InlineData("K11", null)]
    public void ValidatesAndNormalizesSku(string input, string? expected) => Assert.Equal(expected, CatalogRules.NormalizeSku(input));

    [Theory]
    [InlineData("0", false)]
    [InlineData("12.345", false)]
    [InlineData("10000000000.00", false)]
    [InlineData("12.340", true)]
    [InlineData("0.01", true)]
    public void PriceMustFitPositiveUsdPrecision(string value, bool expected) =>
        Assert.Equal(expected, CatalogRules.IsPriceValid(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("{\"material\":\"Linen\",\"lined\":true,\"weight_g\":220}", true)]
    [InlineData("{\"size\":\"M\",\"color\":\"Navy\"}", true)]
    [InlineData("{\"size\":[\"M\",\"S\"]}", false)]
    [InlineData("{\"material\":{\"outer\":\"Cotton\"}}", false)]
    [InlineData("{\"color\":null}", false)]
    [InlineData("{\"size\":\"M\",\"size\":\"S\"}", false)]
    [InlineData("{\"Color\":\"Navy\"}", false)]
    [InlineData("{\"brand\":\"\\u0000\"}", false)]
    [InlineData("{\"weight_g\":1e999999}", false)]
    public void ValidatesFlatProductAndVariantAttributes(string json, bool expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, CatalogRules.AreAttributesValid(document.RootElement));
    }

    [Fact]
    public void AttributeValuesAndObjectHaveSizeLimits()
    {
        Assert.False(CatalogRules.AreAttributesValid(JsonSerializer.SerializeToElement(new { color = new string('x', 129) })));
        var many = Enumerable.Range(0, 17).ToDictionary(index => $"a{index}", _ => "value");
        Assert.False(CatalogRules.AreAttributesValid(JsonSerializer.SerializeToElement(many)));
        var unicode = Enumerable.Range(0, 16).ToDictionary(index => $"a{index}", _ => new string('界', 128));
        Assert.False(CatalogRules.AreAttributesValid(JsonSerializer.SerializeToElement(unicode)));
    }
}
